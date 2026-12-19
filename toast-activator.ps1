#Requires -Version 5.1
<#
.SYNOPSIS
  COM activation server for this plugin's Windows toast notifications.

.DESCRIPTION
  Windows does not reliably dispatch an unpackaged desktop app's
  activationType="protocol" toast click to its registered URL handler on
  Windows 10 19045 or Windows 11 22631. A toast posted under an AUMID with a
  CustomActivator is activated through INotificationActivationCallback
  instead. This script hosts that COM local server, writes the activated
  arguments to the same hand-off file launch.vbs uses, and brings DSH forward
  for a body click (an action button must not steal focus).

  Called by the registry as:
    conhost --headless powershell -File toast-activator.ps1 -PendingFile <path>
  The warmed copy started by index.js also gets -WatchPid <host pid>, so it
  cannot outlive the plugin host even when the host crashes.

  The COM host structure is adapted from chromoany/dsh-notify-me
  (MIT, Copyright (c) 2026 chromoany); see THIRD-PARTY-NOTICES.md.
#>

$ErrorActionPreference = 'Stop'

$pendingFile = ''
$watchPid = 0
$focusPid = 0
$idleMinutes = 10
for ($i = 0; $i -lt $args.Length; $i++) {
  $name = [string]$args[$i]
  if ($i + 1 -ge $args.Length) { continue }
  $value = [string]$args[$i + 1]
  if ($name -eq '-PendingFile') {
    $pendingFile = $value
    $i++
  } elseif ($name -eq '-WatchPid') {
    [int]::TryParse($value, [ref]$watchPid) | Out-Null
    $i++
  } elseif ($name -eq '-FocusPid') {
    [int]::TryParse($value, [ref]$focusPid) | Out-Null
    $i++
  } elseif ($name -eq '-IdleMinutes') {
    $parsed = 0
    if ([int]::TryParse($value, [ref]$parsed) -and $parsed -ge 1 -and $parsed -le 1440) { $idleMinutes = $parsed }
    $i++
  }
}
if ([string]::IsNullOrWhiteSpace($pendingFile)) { exit 2 }
$pendingFile = [IO.Path]::GetFullPath($pendingFile)

$CLSID = '{88A7E2D8-54F6-4BF5-89A0-B19CD6D51157}'

$source = @'
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DshSessionToast
{
    [ComImport]
    [Guid("00000001-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IClassFactory
    {
        [PreserveSig]
        int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr obj);
        [PreserveSig]
        int LockServer(bool lockIt);
    }

    [ComVisible(true)]
    [Guid("53E31837-6600-4A81-9395-75CFFE746F94")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface INotificationActivationCallback
    {
        void Activate(
            [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string invokedArgs,
            IntPtr data,
            uint count);
    }

    public static class Inbox
    {
        public static string PendingFile = "";
        public static int FocusPid = 0;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")]
        static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern void SwitchToThisWindow(IntPtr hwnd, bool altTab);
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(uint processId);
        [DllImport("user32.dll")]
        static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachFlag);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr hwnd, StringBuilder buffer, int capacity);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr hwnd, StringBuilder buffer, int capacity);
        [DllImport("user32.dll")]
        static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        static IntPtr FindDshWindow()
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
                    if (FocusPid > 0 && (int)pid == FocusPid)
                    {
                        if (chrome) { preferred = hwnd; return false; }
                        if (titled == IntPtr.Zero) titled = hwnd;
                        return true;
                    }
                    if (chrome && fallback == IntPtr.Zero)
                    {
                        string processName = "";
                        try { processName = Process.GetProcessById((int)pid).ProcessName; }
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

        static bool RaiseOnce(IntPtr target)
        {
            IntPtr before = GetForegroundWindow();
            if (IsIconic(target)) ShowWindow(target, 9); // SW_RESTORE
            else if (!IsWindowVisible(target)) ShowWindow(target, 5); // SW_SHOW
            uint pid;
            uint targetThread = GetWindowThreadProcessId(target, out pid);
            uint foregroundPid;
            uint foregroundThread = GetWindowThreadProcessId(before, out foregroundPid);
            uint selfThread = GetCurrentThreadId();
            bool attachedForeground = false;
            bool attachedTarget = false;
            if (foregroundThread != 0 && foregroundThread != selfThread)
                attachedForeground = AttachThreadInput(selfThread, foregroundThread, true);
            if (targetThread != 0 && targetThread != selfThread && targetThread != foregroundThread)
                attachedTarget = AttachThreadInput(selfThread, targetThread, true);
            try
            {
                AllowSetForegroundWindow(pid);
                SetForegroundWindow(target);
                BringWindowToTop(target);
                if (GetForegroundWindow() != target) SwitchToThisWindow(target, true);
            }
            finally
            {
                if (attachedForeground) AttachThreadInput(selfThread, foregroundThread, false);
                if (attachedTarget) AttachThreadInput(selfThread, targetThread, false);
            }
            return GetForegroundWindow() == target;
        }

        static bool DismissShellSurface(IntPtr surface)
        {
            if (surface == IntPtr.Zero) return false;
            try
            {
                uint pid;
                GetWindowThreadProcessId(surface, out pid);
                string name = Process.GetProcessById((int)pid).ProcessName;
                if (!string.Equals(name, "ShellExperienceHost", StringComparison.OrdinalIgnoreCase)) return false;
            }
            catch { return false; }
            // Action Center's UWP CoreWindow keeps SetForegroundWindow locked;
            // collapse it before trying to raise the desktop app again.
            PostMessage(surface, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
            Thread.Sleep(120);
            if (GetForegroundWindow() == surface)
            {
                keybd_event(0x1B, 0, 0, UIntPtr.Zero); // Escape closes Action Center
                keybd_event(0x1B, 0, 2, UIntPtr.Zero);
                Thread.Sleep(120);
            }
            if (GetForegroundWindow() == surface)
            {
                keybd_event(0x5B, 0, 0, UIntPtr.Zero); // Win+A toggles Action Center
                keybd_event(0x41, 0, 0, UIntPtr.Zero);
                keybd_event(0x41, 0, 2, UIntPtr.Zero);
                keybd_event(0x5B, 0, 2, UIntPtr.Zero);
                Thread.Sleep(150);
            }
            return GetForegroundWindow() != surface;
        }

        // The body click is delivered to this COM server by the shell. Raise
        // the DSH main window here before dsh://open switches the background
        // session; the protocol hand-off alone does not take the foreground.
        // The shell can finish dismissing the toast after Activate returns,
        // so retry briefly on a worker thread if the first raise did not hold.
        public static void BringDshToForeground()
        {
            IntPtr target = FindDshWindow();
            if (target == IntPtr.Zero) return;
            if (RaiseOnce(target)) return;
            Thread retry = new Thread(delegate()
            {
                int[] waits = new int[] { 70, 100, 150, 200, 300, 400, 600 };
                bool nudged = false;
                bool dismissed = false;
                for (int i = 0; i < waits.Length; i++)
                {
                    Thread.Sleep(waits[i]);
                    if (GetForegroundWindow() == target)
                    {
                        return;
                    }
                    if (!dismissed && DismissShellSurface(GetForegroundWindow()))
                    {
                        dismissed = true;
                        if (GetForegroundWindow() == target) return;
                    }
                    if (!nudged)
                    {
                        keybd_event(0x12, 0, 0, UIntPtr.Zero);
                        keybd_event(0x12, 0, 2, UIntPtr.Zero);
                        nudged = true;
                    }
                    if (RaiseOnce(target)) return;
                }
            });
            retry.IsBackground = true;
            retry.Start();
        }

        public static void Record(string invokedArgs)
        {
            string text = invokedArgs == null ? "" : invokedArgs.Trim();
            if (text.Length == 0) return;
            string path = PendingFile;
            if (path == null || path.Length == 0) return;

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                bool moved = false;
                try
                {
                    if (File.Exists(path))
                    {
                        File.Replace(temp, path, null, true);
                        moved = true;
                    }
                    else
                    {
                        File.Move(temp, path);
                        moved = true;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (!moved)
                {
                    try { File.Copy(temp, path, true); } catch (Exception) { }
                }
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
            }

            if (text.IndexOf("action=", StringComparison.OrdinalIgnoreCase) < 0)
            {
                try { BringDshToForeground(); } catch (Exception) { }
                try
                {
                    ProcessStartInfo start = new ProcessStartInfo("dsh://open");
                    start.UseShellExecute = true;
                    Process.Start(start);
                }
                catch (Exception) { }
            }
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public class ToastActivator : INotificationActivationCallback
    {
        public void Activate(string appUserModelId, string invokedArgs, IntPtr data, uint count)
        {
            try { Inbox.Record(invokedArgs); } catch (Exception) { }
            Server.Touch();
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public class Factory : IClassFactory
    {
        public int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr obj)
        {
            obj = IntPtr.Zero;
            if (outer != IntPtr.Zero) return unchecked((int)0x80040110);
            IntPtr unknown = Marshal.GetIUnknownForObject(new ToastActivator());
            try { return Marshal.QueryInterface(unknown, ref riid, out obj); }
            finally { Marshal.Release(unknown); }
        }

        public int LockServer(bool lockIt) { return 0; }
    }

    public static class Server
    {
        [DllImport("ole32.dll")]
        static extern int CoRegisterClassObject(ref Guid clsid, IClassFactory factory, uint ctx, uint flags, out uint cookie);
        [DllImport("ole32.dll")]
        static extern int CoRevokeClassObject(uint cookie);
        [DllImport("user32.dll")]
        static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")]
        static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")]
        static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32.dll")]
        static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")]
        static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int x;
            public int y;
        }

        const uint WM_QUIT = 0x0012;
        const uint PM_NOREMOVE = 0x0000;

        static readonly object Gate = new object();
        static Timer Idle;
        static Timer Watch;
        static int IdleMs = 600000;
        static uint MainThreadId;
        static bool Stopping;

        static void Quit(object state)
        {
            lock (Gate)
            {
                if (Stopping) return;
                Stopping = true;
            }
            if (!PostThreadMessage(MainThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero))
            {
                Environment.Exit(0);
            }
        }

        public static void Touch()
        {
            lock (Gate)
            {
                if (Idle == null || Stopping) return;
                Idle.Change(Timeout.Infinite, Timeout.Infinite);
                Idle.Change(IdleMs, Timeout.Infinite);
            }
        }

        static void WatchHost(object state)
        {
            bool alive = false;
            try
            {
                using (Process host = Process.GetProcessById((int)state))
                {
                    alive = !host.HasExited;
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            if (!alive) Quit(null);
        }

        public static int Run(string pendingFile, string clsid, int idleMs, int watchPid, int focusPid)
        {
            Inbox.PendingFile = pendingFile;
            Inbox.FocusPid = focusPid;
            IdleMs = idleMs;
            Guid id = new Guid(clsid);
            uint cookie;
            int hr = CoRegisterClassObject(ref id, new Factory(), 4, 1, out cookie);
            if (hr != 0)
            {
                Console.Error.WriteLine("CoRegisterClassObject failed 0x" + hr.ToString("X8"));
                return 3;
            }
            MainThreadId = GetCurrentThreadId();
            MSG warmup;
            PeekMessage(out warmup, IntPtr.Zero, 0, 0, PM_NOREMOVE);
            Idle = new Timer(new TimerCallback(Quit), null, IdleMs, Timeout.Infinite);
            if (watchPid > 0)
            {
                Watch = new Timer(new TimerCallback(WatchHost), watchPid, 1000, 1000);
            }
            MSG msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            lock (Gate)
            {
                Stopping = true;
                Idle.Dispose();
                if (Watch != null) Watch.Dispose();
            }
            CoRevokeClassObject(cookie);
            return 0;
        }
    }
}
'@

try {
  Add-Type -TypeDefinition $source -Language CSharp | Out-Null
} catch {
  [Console]::Error.WriteLine('toast activator Add-Type failed: ' + $_.Exception.ToString())
  exit 4
}

exit [DshSessionToast.Server]::Run($pendingFile, $CLSID, $idleMinutes * 60 * 1000, $watchPid, $focusPid)

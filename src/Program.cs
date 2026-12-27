using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

[assembly: AssemblyTitle("MagnetSnap")]
[assembly: AssemblyVersion("1.1.0.0")]

namespace MagnetSnap
{
    // ドラッグ中の座標表示。クリックは素通しする
    class Popup
    {
        const int W = 330, H = 34;
        static readonly Native.WndProc proc = Proc;
        static IntPtr brush, font;
        static string text = "";
        IntPtr wnd;
        bool shown;
        RECT last;

        public void Show(IntPtr target, ref RECT r)
        {
            if (shown && r.Same(ref last)) return;
            last = r;
            text = r.L + ", " + r.T + "    " + r.W + " × " + r.H;
            if (wnd == IntPtr.Zero) Create();
            if (!shown)
            {
                var mi = new MONITORINFO(); mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                Native.GetMonitorInfo(Native.MonitorFromWindow(target, 2), ref mi);
                Native.SetWindowPos(wnd, (IntPtr)(-1), (mi.rcWork.L + mi.rcWork.R - W) / 2, (mi.rcWork.T + mi.rcWork.B - H) / 2, W, H, 0x50);
                shown = true;
            }
            Native.InvalidateRect(wnd, IntPtr.Zero, false);
        }

        public void Hide() { if (shown) { Native.ShowWindow(wnd, 0); shown = false; } }
        public void Dispose() { if (wnd != IntPtr.Zero) Native.DestroyWindow(wnd); }

        void Create()
        {
            IntPtr inst = Native.GetModuleHandle(null);
            var c = new WNDCLASS(); c.lpfnWndProc = proc; c.hInstance = inst; c.lpszClassName = "MagnetSnapPopup";
            Native.RegisterClass(ref c);
            brush = Native.CreateSolidBrush(0x302820);
            font = Native.CreateFont(-18, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Yu Gothic UI");
            // LAYERED | TRANSPARENT | NOACTIVATE | TOOLWINDOW | TOPMOST
            wnd = Native.CreateWindowEx(0x080800A8, "MagnetSnapPopup", "", 0x80000000, 0, 0, W, H, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
            Native.SetLayeredWindowAttributes(wnd, 0, 205, 2);
        }

        static IntPtr Proc(IntPtr h, uint m, IntPtr w, IntPtr l)
        {
            if (m != 0x0F) return Native.DefWindowProc(h, m, w, l);
            PAINTSTRUCT ps;
            IntPtr dc = Native.BeginPaint(h, out ps);
            RECT r; r.L = 0; r.T = 0; r.R = W; r.B = H;
            Native.FillRect(dc, ref r, brush);
            Native.SelectObject(dc, font);
            Native.SetTextColor(dc, 0xFFFFFF);
            Native.SetBkMode(dc, 1);
            Native.DrawText(dc, text, -1, ref r, 0x25); // 中央・1行
            Native.EndPaint(h, ref ps);
            return IntPtr.Zero;
        }
    }

    static class Program
    {
        public const string CLASS = "MagnetSnapMain";
        public const uint WM_RELOAD = 0x8001, WM_OPEN = 0x8002;
        const uint WM_TRAY = 0x8003;

        static readonly Native.WndProc proc = Proc;
        static Snapper snapper;
        static NOTIFYICONDATA tray;
        static uint taskbarCreated;
        static Process settings;

        [STAThread]
        static int Main(string[] args)
        {
            string a = args.Length > 0 ? args[0] : "";
            if (a == "/settings") { RunSettings(); return 0; }
            if (a == "/task-on") return Startup.CreateTask();
            if (a == "/task-off") return Startup.DeleteTask();

            bool created;
            using (var mutex = new Mutex(false, "Local\\MagnetSnap", out created))
            {
                bool own;
                // 管理者で再起動した時は、前の自分が終わるのを待つ
                try { own = mutex.WaitOne(a == "/restart" ? 5000 : 0); }
                catch (AbandonedMutexException) { own = true; }
                if (!own)
                {
                    Native.PostMessage(Native.FindWindow(CLASS, null), WM_OPEN, IntPtr.Zero, IntPtr.Zero);
                    return 0;
                }
                Resident();
                mutex.ReleaseMutex();
            }
            return 0;
        }

        // WinFormsは設定用の別プロセスだけで読み込み、常駐側のメモリを増やさない
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunSettings() { SettingsForm.Run(); }

        static void Resident()
        {
            IntPtr inst = Native.GetModuleHandle(null);
            var c = new WNDCLASS(); c.lpfnWndProc = proc; c.hInstance = inst; c.lpszClassName = CLASS;
            Native.RegisterClass(ref c);
            IntPtr wnd = Native.CreateWindowEx(0, CLASS, "MagnetSnap", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
            taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
            Native.ChangeWindowMessageFilterEx(wnd, taskbarCreated, 1, IntPtr.Zero);
            Native.ChangeWindowMessageFilterEx(wnd, WM_RELOAD, 1, IntPtr.Zero);
            Native.ChangeWindowMessageFilterEx(wnd, WM_OPEN, 1, IntPtr.Zero);

            snapper = new Snapper(wnd, Config.Load());

            tray = new NOTIFYICONDATA();
            tray.cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA));
            tray.hWnd = wnd; tray.uID = 1; tray.uFlags = 7; tray.uCallbackMessage = WM_TRAY;
            tray.hIcon = Native.LoadIcon(inst, (IntPtr)32512);
            tray.szTip = Tip();
            Native.Shell_NotifyIcon(0, ref tray);
            if (!snapper.Ok) Balloon("ウィンドウ移動の監視を開始できませんでした。");
            else if (OldRunning()) Balloon("旧マグネットウィンドウが動いています。二重に吸着するので、旧版は終了してください。");

            Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1)); // 起動時だけ使ったメモリを返す

            MSG m;
            while (Native.GetMessage(out m, IntPtr.Zero, 0, 0) > 0) Native.DispatchMessage(ref m);
            snapper.Dispose();
            Native.Shell_NotifyIcon(2, ref tray);
        }

        static bool OldRunning()
        {
            Process[] a = Process.GetProcessesByName("MgntWnd64"), b = Process.GetProcessesByName("MgntWnd");
            bool any = a.Length + b.Length > 0;
            foreach (var p in a) p.Dispose();
            foreach (var p in b) p.Dispose();
            return any;
        }

        static string Tip()
        {
            return "MagnetSnap" + (IsAdmin() ? " (管理者)" : "") + (snapper.Paused ? " - 一時停止中" : "");
        }

        static void Balloon(string s)
        {
            tray.uFlags = 0x17; tray.szInfo = s; tray.szInfoTitle = "MagnetSnap"; tray.dwInfoFlags = 2;
            Native.Shell_NotifyIcon(1, ref tray);
            tray.uFlags = 7;
        }

        public static bool IsAdmin()
        {
            using (var id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        static void OpenSettings()
        {
            if (settings != null)
            {
                if (!settings.HasExited) { Native.SetForegroundWindow(settings.MainWindowHandle); return; }
                settings.Dispose();
            }
            settings = Process.Start(new ProcessStartInfo(Config.ExePath, "/settings") { UseShellExecute = false });
        }

        static IntPtr Proc(IntPtr h, uint m, IntPtr w, IntPtr l)
        {
            switch (m)
            {
                case 0x113: snapper.OnTimer(w); return IntPtr.Zero;
                case WM_RELOAD: snapper.Stop(); snapper.Cfg = Config.Load(); return IntPtr.Zero;
                case WM_OPEN: OpenSettings(); return IntPtr.Zero;
                case WM_TRAY:
                    if ((int)l == 0x203) OpenSettings();
                    else if ((int)l == 0x205) Menu(h);
                    return IntPtr.Zero;
                case 0x10: Native.DestroyWindow(h); return IntPtr.Zero;
                case 0x02: Native.PostQuitMessage(0); return IntPtr.Zero;
            }
            if (m == taskbarCreated && m != 0) Native.Shell_NotifyIcon(0, ref tray); // エクスプローラー再起動後
            return Native.DefWindowProc(h, m, w, l);
        }

        static void Menu(IntPtr h)
        {
            IntPtr menu = Native.CreatePopupMenu();
            Native.AppendMenu(menu, 0, (IntPtr)1, "設定(&S)...");
            Native.AppendMenu(menu, snapper.Paused ? 8u : 0u, (IntPtr)2, "一時停止(&P)");
            if (!IsAdmin()) Native.AppendMenu(menu, 0, (IntPtr)3, "管理者として再起動(&A)");
            Native.AppendMenu(menu, 0x800, IntPtr.Zero, null);
            Native.AppendMenu(menu, 0, (IntPtr)4, "終了(&X)");
            POINT p; Native.GetCursorPos(out p);
            Native.SetForegroundWindow(h);
            int id = Native.TrackPopupMenu(menu, 0x102, p.X, p.Y, 0, h, IntPtr.Zero);
            Native.DestroyMenu(menu);
            switch (id)
            {
                case 1: OpenSettings(); break;
                case 2:
                    snapper.Paused = !snapper.Paused;
                    snapper.Stop();
                    tray.szTip = Tip();
                    Native.Shell_NotifyIcon(1, ref tray);
                    break;
                case 3:
                    try
                    {
                        Process.Start(new ProcessStartInfo(Config.ExePath, "/restart") { Verb = "runas", UseShellExecute = true }).Dispose();
                        Native.DestroyWindow(h);
                    }
                    catch (Win32Exception) { } // UACでキャンセル
                    break;
                case 4: Native.DestroyWindow(h); break;
            }
        }
    }
}

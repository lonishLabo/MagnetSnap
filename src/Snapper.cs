using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MagnetSnap
{
    // 仕組み:
    //  ウィンドウは動かさず、ドラッグ中の「カーソル」を吸着位置で止める。
    //  ウィンドウはいつもどおり自分でカーソルに付いてくるので、アプリの種類を問わず、ちらつきもない。
    //  他プロセスへのDLL注入はしない。マウスフックとタイマーはドラッグ中だけ存在する。
    class Snapper
    {
        const uint CAPTURESTART = 8, CAPTUREEND = 9, MOVESTART = 10, MOVEEND = 11;
        const int LO = 1, HI = 2;               // 左/上の辺、右/下の辺
        const int MAXDEPTH = 4;                 // 手前にこの枚数以上重なっているウィンドウは吸着先にしない
        const int TOUCH = 8;                    // これ以下の重なりは、隣に並んでいるだけとみなす
        static readonly IntPtr TICK = (IntPtr)1, WATCH = (IntPtr)2;

        // 吸着先の線。side はこちらのどの辺が付くか、lo..hi は線の長さ方向の範囲、power は吸着の強さ、
        // first は画面の端とタスクバー(届く範囲にあれば、ほかの線より優先する)
        struct Line { public int P, Lo, Hi, Side, Power; public bool First; }

        // 1方向(X または Y)の状態
        struct Axis
        {
            public int Edges;       // 動いている辺
            public int Off;         // 基準辺 - カーソル
            public int Size;        // 幅または高さ
            public int Snap;        // 現在の吸着量
            public int Target, TargetEdge; // 吸着中の線と、付いている辺(0=吸着なし)
            public int Power;       // 吸着中の線の強さ
            public int LastCur, LastEdge; public long Since;
            public bool Corrected; public int CorrectedFor;
            // 以下はリモートデスクトップの時だけ使う
            public int V;           // 吸着がなかった場合のカーソル位置
            public bool Landed;     // カーソルを戻す指示が接続元に届いたか
            public long WarpSince;  // その指示を出した時刻
            public bool Blocked; public int Block, BlockPower; public long BlockSince; // 離れた直後の、基準辺の吸着位置
        }

        public Config Cfg;
        public bool Paused;
        readonly IntPtr wnd;
        readonly Popup popup = new Popup();
        readonly Native.WinEventProc evProc;
        readonly Native.HookProc hookProc;
        readonly Native.EnumProc enumProc;
        readonly Native.MonProc monProc;
        readonly IntPtr evHook, module;
        readonly List<Line> xs = new List<Line>(128), ys = new List<Line>(128);
        readonly List<RECT> above = new List<RECT>(64), mons = new List<RECT>(8);

        IntPtr mouseHook, target;
        bool active, native, known, wasArranged, watching, warping;
        RECT frame0;
        POINT cur0, cur;        // cur: 実際のカーソル位置
        Axis ax, ay;
        int corrections;
        bool remote, sent;      // リモートデスクトップか、直前にカーソルを実際に動かしたか
        POINT prev;             // 直前に届いたカーソル位置

        public Snapper(IntPtr wnd, Config cfg)
        {
            this.wnd = wnd; Cfg = cfg;
            evProc = OnEvent; hookProc = OnMouse; enumProc = OnWindow; monProc = OnMonitor;
            module = Native.GetModuleHandle(null);
            evHook = Native.SetWinEventHook(CAPTURESTART, MOVEEND, IntPtr.Zero, evProc, 0, 0, 2 /*自プロセス除外*/);
        }

        public bool Ok { get { return evHook != IntPtr.Zero; } }

        public void Dispose() { Stop(); Native.UnhookWinEvent(evHook); popup.Dispose(); }

        // ---- ドラッグの開始・終了 ----

        void OnEvent(IntPtr hook, uint ev, IntPtr h, int obj, int child, uint thread, uint time)
        {
            switch (ev)
            {
                case MOVESTART: Stop(); Begin(h, true); break;
                case MOVEEND: if (active && native) Finish(); break;
                case CAPTURESTART:
                    // 標準の移動処理を使わず自前でウィンドウを動かすアプリ向け。
                    // ボタンを押している間だけ、ウィンドウが動き始めるかを見張る
                    if (active || Paused || !Native.ButtonDown()) break;
                    target = Native.GetAncestor(h, 2);
                    if (target == IntPtr.Zero || IsShell(target) || !Native.Frame(target, out frame0)) break;
                    Native.GetCursorPos(out cur0);
                    watching = true;
                    Native.SetTimer(wnd, WATCH, 30, IntPtr.Zero);
                    break;
                case CAPTUREEND:
                    if (active && !native) Finish();
                    StopWatch();
                    break;
            }
        }

        void StopWatch()
        {
            if (watching) { watching = false; Native.KillTimer(wnd, WATCH); }
        }

        public void OnTimer(IntPtr id)
        {
            if (id == TICK) Tick();
            else if (watching)
            {
                RECT r; POINT p;
                if (!Native.ButtonDown()) { StopWatch(); return; }
                if (!Native.Frame(target, out r) || r.Same(ref frame0)) return;
                Native.GetCursorPos(out p);
                RECT f = frame0; POINT c = cur0; IntPtr h = target;
                StopWatch();
                if (p.X == c.X && p.Y == c.Y) return; // カーソルと無関係に動いた
                Begin(h, false);
                if (active) { frame0 = f; cur0 = c; }
            }
        }

        void Begin(IntPtr h, bool isNative)
        {
            StopWatch();
            if (Paused || !Native.ButtonDown() || Cfg.Excluded(h)) return;
            if ((Native.GetWindowLong(h, -16) & 0x40000000) != 0) return; // 子ウィンドウ
            if (!Native.Frame(h, out frame0)) return;
            target = h; native = isNative; known = false; corrections = 0;
            wasArranged = Native.Arranged(h);
            ax = new Axis(); ay = new Axis();
            Native.GetCursorPos(out cur0); cur = prev = cur0;
            remote = Native.GetSystemMetrics(0x1000) != 0; sent = false;
            Collect();
            mouseHook = Native.SetWindowsHookEx(14, hookProc, module, 0);
            if (mouseHook == IntPtr.Zero) return;
            active = true;
            Native.SetTimer(wnd, TICK, 15, IntPtr.Zero);
        }

        public void Stop()
        {
            StopWatch();
            if (!active) return;
            active = false;
            Native.KillTimer(wnd, TICK);
            Native.UnhookWindowsHookEx(mouseHook);
            mouseHook = IntPtr.Zero;
            popup.Hide();
        }

        // 終了時に数ピクセルずれていれば仕上げる(素早く離した時、ドラッグ中に中身を表示しない設定の時)
        void Finish()
        {
            bool wasKnown = known;
            Stop();
            RECT r;
            if (Native.Arranged(target) || !Native.Frame(target, out r)) return;
            if (!wasKnown)
            {
                if (!Identify(ref r)) return;
                Compute(cur);
            }
            int dl = 0, dt = 0, dr = 0, db = 0;
            Residual(ref ax, r.L, r.R, ref dl, ref dr);
            Residual(ref ay, r.T, r.B, ref dt, ref db);
            if ((dl | dt | dr | db) == 0) return;
            RECT w;
            if (!Native.GetWindowRect(target, out w)) return;
            Native.SetWindowPos(target, IntPtr.Zero, w.L + dl, w.T + dt, w.W + dr - dl, w.H + db - dt,
                0x4214 | (dl == dr && dt == db ? 1u : 0u)); // NOZORDER|NOACTIVATE|NOOWNERZORDER|ASYNC
        }

        void Residual(ref Axis a, int lo, int hi, ref int dlo, ref int dhi)
        {
            if (a.TargetEdge == 0) return;
            int d = a.Target - (a.TargetEdge == LO ? lo : hi);
            if (Math.Abs(d) > a.Power) return;
            if ((a.Edges & LO) != 0) dlo = d;
            if ((a.Edges & HI) != 0) dhi = d;
        }

        // ---- ドラッグ中 ----

        IntPtr OnMouse(int code, IntPtr w, IntPtr l)
        {
            if (code == 0 && active && !warping && w == (IntPtr)0x200)
            {
                POINT p = ((MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT))).pt;
                if (p.X != cur.X || p.Y != cur.Y)
                {
                    if (!known) { RECT r; if (Native.Frame(target, out r)) Identify(ref r); }
                    if (known && remote)
                    {
                        corrections = 0;
                        POINT v;
                        if (StepRemote(p, out v)) { Warp(v); return (IntPtr)1; }
                    }
                    else if (known)
                    {
                        corrections = 0;
                        // 吸着で止めている分を戻した、本来のカーソル位置
                        POINT v; v.X = p.X - ax.Snap; v.Y = p.Y - ay.Snap;
                        bool held = ax.Snap != 0 || ay.Snap != 0;
                        Compute(v);
                        if (held || ax.Snap != 0 || ay.Snap != 0) { Warp(v); return (IntPtr)1; }
                    }
                    cur = p;
                }
            }
            return Native.CallNextHookEx(mouseHook, code, w, l);
        }

        // リモートデスクトップでは、接続元のカーソル位置がそのまま届き、カーソルを戻す指示は遅れて効く。
        // 離れる時にカーソルを動かすと、遅れて届いた位置でまた吸着して震えるので、その場から離す。
        // 戻り値: カーソルを線の位置に置く必要があるか
        bool StepRemote(POINT p, out POINT v)
        {
            Axis x0 = ax, y0 = ay;
            v.X = Virtual(ref ax, p.X, prev.X, cur.X); v.Y = Virtual(ref ay, p.Y, prev.Y, cur.Y);
            // 線に沿って動かしている間の小さな手ぶれは、離す動きに数えない
            int dx = Math.Abs(v.X - ax.V), dy = Math.Abs(v.Y - ay.V);
            if (ax.TargetEdge != 0 && ay.TargetEdge == 0 && dy >= dx * 3) v.X = ax.V;
            if (ay.TargetEdge != 0 && ax.TargetEdge == 0 && dx >= dy * 3) v.Y = ay.V;
            Compute(v);
            bool rx = Released(ref ax, ref x0, v.X), ry = Released(ref ay, ref y0, v.Y);
            if (rx) v.X = p.X;
            if (ry) v.Y = p.Y;
            if (rx || ry) Compute(v);
            Settle(ref ax, v.X, p.X, cur.X, x0.TargetEdge != 0);
            Settle(ref ay, v.Y, p.Y, cur.Y, y0.TargetEdge != 0);
            prev = p;
            int cx = v.X + ax.Snap, cy = v.Y + ay.Snap;
            bool warp = cx != p.X || cy != p.Y;
            sent = warp && (cx != cur.X || cy != cur.Y);
            return warp;
        }

        // 吸着中の本来の位置。戻す指示が効いた後は戻した位置から、効く前や動かしていない時は前回の位置から測る
        int Virtual(ref Axis a, int p, int last, int c)
        {
            if (a.TargetEdge == 0) return p;
            if (!a.Landed && Math.Abs(p - c) < Math.Abs(p - last)) { a.Landed = true; return a.V + p - c; }
            // 一定の速さで動かしていると位置だけでは見分けられないので、0.1秒たてば届いたとみなす
            if (!a.Landed && Stopwatch.GetTimestamp() - a.WarpSince > Stopwatch.Frequency / 10) a.Landed = true;
            return a.V + p - (a.Landed && sent ? c : last);
        }

        // 吸着が外れたか。離れた位置の線へ直接移ると往復することがあるので、その場合もいったん外す
        static bool Released(ref Axis a, ref Axis old, int v)
        {
            int was = old.V + old.Snap + old.Off;
            if (old.TargetEdge == 0 || (a.TargetEdge != 0 && Math.Abs(v + a.Snap + a.Off - was) <= old.Power)) return false;
            a.Blocked = true; a.Block = was; a.BlockPower = old.Power;
            a.BlockSince = Stopwatch.GetTimestamp();
            return true;
        }

        static void Settle(ref Axis a, int v, int p, int c, bool held)
        {
            a.V = v;
            int to = v + a.Snap;
            if (a.TargetEdge != 0 && (!held || to != c)) { a.Landed = Math.Abs(p - to) <= 2; a.WarpSince = Stopwatch.GetTimestamp(); }
        }

        void Warp(POINT v)
        {
            warping = true;
            Native.SetCursorPos(v.X + ax.Snap, v.Y + ay.Snap);
            warping = false;
            Native.GetCursorPos(out cur);
        }

        void Tick()
        {
            if (!active) return;
            if (!Native.ButtonDown())
            {
                // 終了通知が来ない場合の保険。標準の移動なら MOVEEND を少し待つ
                if (++corrections > 20) Stop();
                return;
            }
            RECT r;
            if (!Native.Frame(target, out r)) { Stop(); return; }
            if (!known && !Identify(ref r)) return;

            // カーソルとウィンドウが両方止まっている方向は、辺との距離を実測し直す
            bool changed = Measure(ref ax, r.L, r.R, cur.X) | Measure(ref ay, r.T, r.B, cur.Y);
            if (changed && corrections++ < 3)
            {
                POINT v; v.X = cur.X - ax.Snap; v.Y = cur.Y - ay.Snap;
                int sx = ax.Snap, sy = ay.Snap;
                Compute(v);
                if (sx != ax.Snap || sy != ay.Snap)
                {
                    ax.V = v.X; ay.V = v.Y;
                    if (sx != ax.Snap) { ax.Landed = false; ax.WarpSince = Stopwatch.GetTimestamp(); }
                    if (sy != ay.Snap) { ay.Landed = false; ay.WarpSince = Stopwatch.GetTimestamp(); }
                    sent = true;
                    Warp(v);
                }
            }
            if (Cfg.Popup) popup.Show(target, ref r);
        }

        static bool Measure(ref Axis a, int lo, int hi, int c)
        {
            int edge = a.Edges == HI ? hi : lo;
            long now = Stopwatch.GetTimestamp();
            if (c != a.LastCur || edge != a.LastEdge)
            {
                a.LastCur = c; a.LastEdge = edge; a.Since = now;
                return false;
            }
            if (now - a.Since < Stopwatch.Frequency * 40 / 1000) return false;
            // サイズ変更では補正しない。文字幅単位でしか大きさが変わらないウィンドウ(ターミナル等)や
            // 最小サイズに達したウィンドウは線にぴったり止まれず、補正が積み重なって外れてしまう。
            // 端数は離した時に Finish で合わせる
            if (a.Edges != (LO | HI) || (a.Off == edge - c && a.Size == hi - lo)) return false;
            // 移動でも、同じ線に対する補正は一度だけ
            if (a.TargetEdge != 0)
            {
                if (a.Corrected && a.CorrectedFor == a.Target) return false;
                a.Corrected = true; a.CorrectedFor = a.Target;
            }
            else a.Corrected = false;
            a.Off = edge - c; a.Size = hi - lo;
            return true;
        }

        // 最初に動いた辺から「移動」か「どの辺のサイズ変更」かを見分ける
        bool Identify(ref RECT r)
        {
            if (r.Same(ref frame0)) return false;
            int ex = (r.L != frame0.L ? LO : 0) | (r.R != frame0.R ? HI : 0);
            int ey = (r.T != frame0.T ? LO : 0) | (r.B != frame0.B ? HI : 0);
            bool sameSize = r.W == frame0.W && r.H == frame0.H;
            bool resize = !sameSize && Grabbed(ex, cur0.X, frame0.L, frame0.R) && Grabbed(ey, cur0.Y, frame0.T, frame0.B);
            RECT b = frame0; POINT c = cur0;
            if (!resize)
            {
                ex = ey = LO | HI;
                // 最大化解除などで大きさが変わった時は、今の位置を基準にする
                if (!sameSize || wasArranged) { b = r; Native.GetCursorPos(out c); }
            }
            else
            {
                // 角をつかんで片方向だけ先に動いた場合にも、もう片方を拾う
                if (ex == 0) ex = NearEdge(cur0.X, frame0.L, frame0.R);
                if (ey == 0) ey = NearEdge(cur0.Y, frame0.T, frame0.B);
            }
            ax.Edges = ex; ax.Size = b.W; ax.Off = (ex == HI ? b.R : b.L) - c.X;
            ay.Edges = ey; ay.Size = b.H; ay.Off = (ey == HI ? b.B : b.T) - c.Y;
            known = true;
            return true;
        }

        static bool Grabbed(int e, int c, int lo, int hi)
        {
            if (e == (LO | HI)) return false;
            return e == 0 || Math.Abs(c - (e == LO ? lo : hi)) <= 24;
        }

        static int NearEdge(int c, int lo, int hi)
        {
            return Math.Abs(c - lo) <= 10 ? LO : Math.Abs(c - hi) <= 10 ? HI : 0;
        }

        void Compute(POINT v)
        {
            ax.Snap = ay.Snap = ax.TargetEdge = ay.TargetEdge = 0;
            if (Cfg.ModKey != 0 && (Native.GetAsyncKeyState(0x0F + Cfg.ModKey) < 0) != Cfg.ModOnly) return;
            int l, r, t, b;
            Range(ref ax, v.X, frame0.L, frame0.R, out l, out r);
            Range(ref ay, v.Y, frame0.T, frame0.B, out t, out b);
            Find(ref ax, xs, l, r, t, b);
            Find(ref ay, ys, t, b, l, r);
            // 吸着させるとカーソルが画面外に出る場合は吸着しない
            POINT o; o.X = v.X + ax.Snap; o.Y = v.Y + ay.Snap;
            if (Native.MonitorFromPoint(o, 0) == IntPtr.Zero)
                ax.Snap = ay.Snap = ax.TargetEdge = ay.TargetEdge = 0;
        }

        static void Range(ref Axis a, int c, int lo0, int hi0, out int lo, out int hi)
        {
            int e = c + a.Off;
            if (a.Edges == (LO | HI)) { lo = e; hi = e + a.Size; }
            else { lo = a.Edges == LO ? e : lo0; hi = a.Edges == HI ? e : hi0; }
        }

        void Find(ref Axis a, List<Line> lines, int lo, int hi, int plo, int phi)
        {
            int best = int.MaxValue; bool first = false;
            // 離れた後の0.3秒間は、遅れて届く古い位置で付き直さないよう、どの線にも付かない。
            // その後も、いったん「強さ」より離れるまでは、元の位置へ引き戻す線には付かない。
            // 両側の辺が別々の線に密着していることがあるので、線ではなく位置で比べる
            int pos = a.Edges == HI ? hi : lo;
            if (a.Blocked)
            {
                if (Stopwatch.GetTimestamp() - a.BlockSince < Stopwatch.Frequency * 3 / 10) return;
                if (Math.Abs(a.Block - pos) > a.BlockPower) a.Blocked = false;
            }
            for (int i = 0; i < lines.Count; i++)
            {
                Line n = lines[i];
                if (plo - n.Power > n.Hi || phi + n.Power < n.Lo) continue;
                if ((n.Side & a.Edges & LO) != 0 && !Back(ref a, pos + n.P - lo)) Try(ref a, ref best, ref first, ref n, lo, LO);
                if ((n.Side & a.Edges & HI) != 0 && !Back(ref a, pos + n.P - hi)) Try(ref a, ref best, ref first, ref n, hi, HI);
            }
        }

        static bool Back(ref Axis a, int pos) { return a.Blocked && Math.Abs(pos - a.Block) <= a.BlockPower; }

        static void Try(ref Axis a, ref int best, ref bool first, ref Line n, int edge, int which)
        {
            int d = Math.Abs(n.P - edge);
            if (d > n.Power || (n.First == first ? d >= best : first)) return;
            best = d; first = n.First; a.Snap = n.P - edge; a.Target = n.P; a.TargetEdge = which; a.Power = n.Power;
        }

        // ---- 吸着先の収集(ドラッグ開始時に一度だけ) ----

        void Collect()
        {
            xs.Clear(); ys.Clear(); above.Clear(); mons.Clear();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, monProc, IntPtr.Zero);
            if (Cfg.Window) Native.EnumWindows(enumProc, IntPtr.Zero);
        }

        bool OnMonitor(IntPtr mon, IntPtr dc, IntPtr rc, IntPtr l)
        {
            var mi = new MONITORINFO(); mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (!Native.GetMonitorInfo(mon, ref mi)) return true;
            mons.Add(mi.rcMonitor);
            int s = Cfg.Magnetism;
            if (Cfg.Desktop) Edges(ref mi.rcMonitor, LO, HI, s, true);
            if (Cfg.Taskbar) Edges(ref mi.rcWork, LO, HI, s, true);
            RECT g = Cfg.GridWork ? mi.rcWork : mi.rcMonitor;
            if (Cfg.GridLine)
            {
                for (int i = 1; i <= Cfg.GridLineX; i++) Add(xs, g.L + g.W * i / (Cfg.GridLineX + 1), g.T, g.B, 3, s);
                for (int i = 1; i <= Cfg.GridLineY; i++) Add(ys, g.T + g.H * i / (Cfg.GridLineY + 1), g.L, g.R, 3, s);
            }
            if (Cfg.GridPixel)
            {
                for (int x = g.L + Cfg.GridPixelX; x < g.R; x += Cfg.GridPixelX) Add(xs, x, g.T, g.B, 3, s);
                for (int y = g.T + Cfg.GridPixelY; y < g.B; y += Cfg.GridPixelY) Add(ys, y, g.L, g.R, 3, s);
            }
            return true;
        }

        bool OnWindow(IntPtr h, IntPtr l)
        {
            RECT r;
            if (h == target || !IsCandidate(h) || !Native.Frame(h, out r) || r.W < 32 || r.H < 16) return true;
            int depth = Depth(ref r, above);
            if (depth < 0) return true;
            above.Add(r);
            if (depth >= MAXDEPTH || Cfg.Excluded(h)) return true;
            Edges(ref r, Cfg.OnlyOuter ? HI : 3, Cfg.OnlyOuter ? LO : 3, Weaken(Cfg.MagnetismWindow, depth), false);
            return true;
        }

        // 手前に重なっているウィンドウの枚数。手前の1枚に完全に隠れていれば -1
        static int Depth(ref RECT r, List<RECT> above)
        {
            int n = 0;
            for (int i = 0; i < above.Count; i++)
            {
                RECT a = above[i];
                if (r.L >= a.L && r.T >= a.T && r.R <= a.R && r.B <= a.B) return -1;
                if (Math.Min(r.R, a.R) - Math.Max(r.L, a.L) > TOUCH && Math.Min(r.B, a.B) - Math.Max(r.T, a.T) > TOUCH) n++;
            }
            return n;
        }

        // 背面側ほど弱くする。1枚重なるごとに半分(端数は切り上げ)
        static int Weaken(int power, int depth) { return (power + (1 << depth) - 1) >> depth; }

        static void Add(List<Line> to, int p, int lo, int hi, int side, int power, bool first = false)
        {
            Line n; n.P = p; n.Lo = lo; n.Hi = hi; n.Side = side; n.Power = power; n.First = first;
            to.Add(n);
        }

        void Edges(ref RECT r, int loSide, int hiSide, int power, bool first)
        {
            Add(xs, r.L, r.T, r.B, loSide, power, first); Add(xs, r.R, r.T, r.B, hiSide, power, first);
            Add(ys, r.T, r.L, r.R, loSide, power, first); Add(ys, r.B, r.L, r.R, hiSide, power, first);
        }

        // 画面に見えている通常のウィンドウか
        public static bool IsCandidate(IntPtr h)
        {
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return false;
            int ex = Native.GetWindowLong(h, -20), st = Native.GetWindowLong(h, -16);
            if ((ex & 0x20) != 0) return false;                                     // クリック透過
            if ((ex & 0x08000080) != 0 && (st & 0xC00000) != 0xC00000) return false; // タイトルのない補助ウィンドウ
            return !Native.Cloaked(h) && !IsShell(h);
        }

        static bool IsShell(IntPtr h)
        {
            string c = Native.ClassOf(h);
            return c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd";
        }
    }
}

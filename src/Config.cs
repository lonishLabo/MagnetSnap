using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MagnetSnap
{
    // キー名は旧マグネットウィンドウの MgntWnd.ini に合わせてあり、初回はそのまま引き継ぐ
    class Config
    {
        public int Magnetism = 20;      // 画面の端、タスクバー、グリッドの強さ
        public int MagnetismWindow = 20; // ウィンドウ同士の強さ
        public bool Desktop = true, Taskbar = true, Window = true, OnlyOuter;
        public bool GridLine, GridPixel, GridWork = true;
        public int GridLineX = 7, GridLineY = 5, GridPixelX = 128, GridPixelY = 128;
        public bool Popup = true;
        public int ModKey = 2;          // 0:なし 1:Shift 2:Ctrl 3:Alt
        public bool ModOnly;            // true: 押している間だけ吸着
        public List<string> Exclude = new List<string>(); // クラス名|タイトルの一部

        public static string ExePath { get { return System.Reflection.Assembly.GetExecutingAssembly().Location; } }
        static string IniPath { get { return Path.ChangeExtension(ExePath, ".ini"); } }

        public static Config Load()
        {
            var c = new Config { MagnetismWindow = 0 };
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"3rd Project\MagnetWindow\MgntWnd.ini");
            string path = File.Exists(IniPath) ? IniPath : old;
            try
            {
                if (File.Exists(path))
                    foreach (string line in File.ReadAllLines(path, Encoding.UTF8)) c.Set(line);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (c.MagnetismWindow == 0) c.MagnetismWindow = c.Magnetism; // 1.0.0以前の設定には項目がない
            return c;
        }

        void Set(string line)
        {
            int i = line.IndexOf('=');
            if (i <= 0) return;
            string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
            if (k == "Exclude") { if (v.Length > 1) Exclude.Add(v); return; }
            int n;
            if (!int.TryParse(v, out n)) return;
            switch (k)
            {
                case "Magnetism": Magnetism = Clamp(n, 1, 100); break;
                case "MagnetismWindow": MagnetismWindow = Clamp(n, 1, 100); break;
                case "ChkDesktop": Desktop = n != 0; break;
                case "ChkTaskbar": Taskbar = n != 0; break;
                case "ChkWindow": Window = n != 0; break;
                case "ChkOnlyOuterSnap": OnlyOuter = n != 0; break;
                case "ChkGridLine": GridLine = n != 0; break;
                case "ChkGridPixel": GridPixel = n != 0; break;
                case "ChkGridLineCalkWork": GridWork = n != 0; break;
                case "GridLineX": GridLineX = Clamp(n, 1, 50); break;
                case "GridLineY": GridLineY = Clamp(n, 1, 50); break;
                case "GridPixelX": GridPixelX = Clamp(n, 16, 2000); break;
                case "GridPixelY": GridPixelY = Clamp(n, 16, 2000); break;
                case "ChkPopupRect": Popup = n != 0; break;
                case "ModKey": ModKey = Clamp(n, 0, 3); break;
                case "ModOnly": ModOnly = n != 0; break;
            }
        }

        static int Clamp(int n, int lo, int hi) { return Math.Max(lo, Math.Min(hi, n)); }

        public void Save()
        {
            var s = new StringBuilder("[setting]\r\n");
            Put(s, "Magnetism", Magnetism); Put(s, "MagnetismWindow", MagnetismWindow);
            Put(s, "ChkDesktop", Desktop); Put(s, "ChkTaskbar", Taskbar);
            Put(s, "ChkWindow", Window); Put(s, "ChkOnlyOuterSnap", OnlyOuter);
            Put(s, "ChkGridLine", GridLine); Put(s, "GridLineX", GridLineX); Put(s, "GridLineY", GridLineY);
            Put(s, "ChkGridPixel", GridPixel); Put(s, "GridPixelX", GridPixelX); Put(s, "GridPixelY", GridPixelY);
            Put(s, "ChkGridLineCalkWork", GridWork);
            Put(s, "ChkPopupRect", Popup);
            Put(s, "ModKey", ModKey); Put(s, "ModOnly", ModOnly);
            foreach (string e in Exclude) s.Append("Exclude=").Append(e).Append("\r\n");
            File.WriteAllText(IniPath, s.ToString(), Encoding.UTF8);
        }

        static void Put(StringBuilder s, string k, int v) { s.Append(k).Append('=').Append(v).Append("\r\n"); }
        static void Put(StringBuilder s, string k, bool v) { Put(s, k, v ? 1 : 0); }

        public bool Excluded(IntPtr h)
        {
            if (Exclude.Count == 0) return false;
            string cls = Native.ClassOf(h), title = Native.TitleOf(h);
            foreach (string e in Exclude)
            {
                int i = e.IndexOf('|');
                string c = i < 0 ? e : e.Substring(0, i), t = i < 0 ? "" : e.Substring(i + 1);
                if (c.Length == 0 && t.Length == 0) continue;
                if ((c.Length == 0 || c == cls) && (t.Length == 0 || title.Contains(t))) return true;
            }
            return false;
        }
    }
}

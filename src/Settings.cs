using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MagnetSnap
{
    // 自動起動。通常はRunキー、管理者としての起動はタスクスケジューラを使う(ログオン時にUACが出ない)
    static class Startup
    {
        const string RUN = @"Software\Microsoft\Windows\CurrentVersion\Run", NAME = "MagnetSnap";

        // 0:しない 1:通常 2:管理者
        public static int Get()
        {
            if (Schtasks("/Query /TN " + NAME) == 0) return 2;
            using (var k = Registry.CurrentUser.OpenSubKey(RUN))
                return k != null && k.GetValue(NAME) != null ? 1 : 0;
        }

        public static bool Set(int now, int want)
        {
            if (now == want) return true;
            if (now == 2 && !Elevated("/task-off")) return false;
            if (want == 2 && !Elevated("/task-on")) return false;
            using (var k = Registry.CurrentUser.CreateSubKey(RUN))
            {
                if (want == 1) k.SetValue(NAME, "\"" + Config.ExePath + "\"");
                else k.DeleteValue(NAME, false);
            }
            return true;
        }

        static bool Elevated(string arg)
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(Config.ExePath, arg) { Verb = "runas", UseShellExecute = true }))
                {
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch (Win32Exception) { return false; }
        }

        static int Schtasks(string args)
        {
            string exe = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true }))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static int DeleteTask() { return Schtasks("/Delete /F /TN " + NAME); }

        public static int CreateTask()
        {
            string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
            // 既定では72時間で強制終了・バッテリー時は起動しないため、XMLで明示的に外す
            string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<Triggers><LogonTrigger><UserId>" + user + "</UserId></LogonTrigger></Triggers>" +
                "<Principals><Principal id=\"A\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
                "<Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>5</Priority></Settings>" +
                "<Actions Context=\"A\"><Exec><Command>" + SecurityElement.Escape(Config.ExePath) + "</Command></Exec></Actions></Task>";
            string tmp = Path.GetTempFileName();
            try
            {
                File.WriteAllText(tmp, xml, Encoding.Unicode);
                return Schtasks("/Create /F /TN " + NAME + " /XML \"" + tmp + "\"");
            }
            finally { File.Delete(tmp); }
        }
    }

    class SettingsForm : Form
    {
        readonly Config c = Config.Load();
        readonly int startup0 = Startup.Get();
        readonly NumericUpDown mag, magWindow, lx, ly, px, py;
        readonly CheckBox desktop, taskbar, window, outer, line, pixel, work, popup;
        readonly ComboBox key, mode, startup, windows;
        readonly TextBox exclude;

        public static void Run()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SettingsForm());
        }

        SettingsForm()
        {
            SuspendLayout();
            Font = new Font("Yu Gothic UI", 9F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "MagnetSnap 設定";
            Icon = Icon.ExtractAssociatedIcon(Config.ExePath);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(480, 582);

            var g1 = Group("吸着 (強さの単位はピクセル)", 10, 132);
            Label(g1, "画面の端などの強さ", 14, 27); mag = Num(g1, 140, 24, 1, 100, c.Magnetism);
            Label(g1, "ウィンドウ同士の強さ", 235, 27); magWindow = Num(g1, 375, 24, 1, 100, c.MagnetismWindow);
            desktop = Check(g1, "画面の端につく", 14, 56, c.Desktop);
            taskbar = Check(g1, "タスクバーにつく", 235, 56, c.Taskbar);
            window = Check(g1, "ウィンドウ同士でつく", 14, 80, c.Window);
            outer = Check(g1, "外側同士のみつく", 235, 80, c.OnlyOuter);
            popup = Check(g1, "ドラッグ中に座標とサイズを表示する", 14, 104, c.Popup);

            var g2 = Group("グリッド", 148, 112);
            line = Check(g2, "本数で分割", 14, 25, c.GridLine);
            Label(g2, "縦線", 160, 27); lx = Num(g2, 200, 24, 1, 50, c.GridLineX);
            Label(g2, "横線", 290, 27); ly = Num(g2, 330, 24, 1, 50, c.GridLineY);
            pixel = Check(g2, "ピクセル間隔", 14, 54, c.GridPixel);
            Label(g2, "横", 160, 56); px = Num(g2, 200, 53, 16, 2000, c.GridPixelX);
            Label(g2, "縦", 290, 56); py = Num(g2, 330, 53, 16, 2000, c.GridPixelY);
            work = Check(g2, "タスクバーを除いた範囲に配置する", 14, 82, c.GridWork);

            var g3 = Group("キーと起動", 266, 88);
            key = Combo(g3, 14, 24, 80, "なし", "Shift", "Ctrl", "Alt"); key.SelectedIndex = c.ModKey;
            Label(g3, "を押している間は", 100, 27);
            mode = Combo(g3, 205, 24, 150, "吸着しない", "だけ吸着する"); mode.SelectedIndex = c.ModOnly ? 1 : 0;
            Label(g3, "Windows起動時", 14, 57);
            startup = Combo(g3, 120, 54, 325, "自動起動しない", "自動起動する", "管理者として自動起動する (管理者アプリにも効く)");
            startup.SelectedIndex = startup0;

            var g4 = Group("吸着しないウィンドウ (1行に1件: クラス名|タイトルの一部)", 360, 176);
            exclude = new TextBox { Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, AcceptsReturn = true, Location = new Point(14, 24), Size = new Size(431, 108), Text = string.Join("\r\n", c.Exclude.ToArray()) };
            g4.Controls.Add(exclude);
            windows = Combo(g4, 14, 140, 340); windows.DropDownWidth = 431;
            windows.DropDown += delegate { ListWindows(); };
            var add = new Button { Text = "追加", Location = new Point(365, 138), Size = new Size(80, 27) };
            add.Click += delegate
            {
                if (windows.SelectedItem == null) return;
                string s = exclude.Text.TrimEnd();
                exclude.Text = (s.Length > 0 ? s + "\r\n" : "") + windows.SelectedItem;
            };
            g4.Controls.Add(add);

            var ok = new Button { Text = "OK", Location = new Point(290, 545), Size = new Size(85, 28) };
            var cancel = new Button { Text = "キャンセル", Location = new Point(383, 545), Size = new Size(85, 28), DialogResult = DialogResult.Cancel };
            ok.Click += delegate { if (Apply()) Close(); };
            cancel.Click += delegate { Close(); };
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
            ResumeLayout(false);
            PerformAutoScale();
        }

        void ListWindows()
        {
            var items = new List<object>();
            Native.EnumWindows((h, l) =>
            {
                if (h != Handle && Snapper.IsCandidate(h))
                {
                    string s = Native.ClassOf(h) + "|" + Native.TitleOf(h);
                    if (!items.Contains(s)) items.Add(s);
                }
                return true;
            }, IntPtr.Zero);
            windows.Items.Clear();
            windows.Items.AddRange(items.ToArray());
        }

        bool Apply()
        {
            c.Magnetism = (int)mag.Value; c.MagnetismWindow = (int)magWindow.Value;
            c.Desktop = desktop.Checked; c.Taskbar = taskbar.Checked; c.Window = window.Checked;
            c.OnlyOuter = outer.Checked; c.Popup = popup.Checked;
            c.GridLine = line.Checked; c.GridLineX = (int)lx.Value; c.GridLineY = (int)ly.Value;
            c.GridPixel = pixel.Checked; c.GridPixelX = (int)px.Value; c.GridPixelY = (int)py.Value;
            c.GridWork = work.Checked;
            c.ModKey = key.SelectedIndex; c.ModOnly = mode.SelectedIndex == 1;
            c.Exclude.Clear();
            foreach (string s in exclude.Lines) if (s.Trim().Length > 1) c.Exclude.Add(s.Trim());
            try { c.Save(); }
            catch (Exception e)
            {
                if (!(e is IOException) && !(e is UnauthorizedAccessException)) throw;
                MessageBox.Show(this, "設定を保存できませんでした。\r\n" + e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            Native.PostMessage(Native.FindWindow(Program.CLASS, null), Program.WM_RELOAD, IntPtr.Zero, IntPtr.Zero);
            if (!Startup.Set(startup0, startup.SelectedIndex))
            {
                MessageBox.Show(this, "自動起動の設定を変更できませんでした。ほかの設定は保存済みです。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            return true;
        }

        GroupBox Group(string t, int y, int h)
        {
            var g = new GroupBox { Text = t, Location = new Point(10, y), Size = new Size(460, h) };
            Controls.Add(g); return g;
        }
        static void Label(Control p, string t, int x, int y) { p.Controls.Add(new Label { Text = t, Location = new Point(x, y), AutoSize = true }); }
        static CheckBox Check(Control p, string t, int x, int y, bool v)
        {
            var b = new CheckBox { Text = t, Location = new Point(x, y), AutoSize = true, Checked = v };
            p.Controls.Add(b); return b;
        }
        static NumericUpDown Num(Control p, int x, int y, int lo, int hi, int v)
        {
            var n = new NumericUpDown { Location = new Point(x, y), Width = 70, Minimum = lo, Maximum = hi, Value = v };
            p.Controls.Add(n); return n;
        }
        static ComboBox Combo(Control p, int x, int y, int w, params object[] items)
        {
            var b = new ComboBox { Location = new Point(x, y), Width = w, DropDownStyle = ComboBoxStyle.DropDownList };
            b.Items.AddRange(items); p.Controls.Add(b); return b;
        }
    }
}

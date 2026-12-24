// Windows 11 기본 포함 컴파일러(C# 5)로 빌드되므로 최신 C# 문법은 쓰지 않는다.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Windows Capture")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace WindowsCapture
{
    static class Native
    {
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindow(string className, string windowName);
        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (var mutex = new Mutex(true, "WindowsCapture.SingleInstance", out first))
            {
                if (!first)
                {
                    // 이미 실행 중이면(작업 표시줄 아이콘 클릭 등) 실행 중인 쪽에 영역 선택을 요청한다.
                    IntPtr running = Native.FindWindow(null, HotkeyWindow.Title);
                    Native.AllowSetForegroundWindow(-1);
                    if (running != IntPtr.Zero)
                        Native.PostMessage(running, HotkeyWindow.WM_CAPTURE, IntPtr.Zero, IntPtr.Zero);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var app = new TrayApp()) Application.Run(app);
                GC.KeepAlive(mutex);
            }
        }
    }

    sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        public const string Title = "WindowsCapture.MessageWindow";
        public const int WM_CAPTURE = 0x8001;
        const int WM_HOTKEY = 0x0312;
        const uint MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_NOREPEAT = 0x4000;
        public event Action<int> Pressed;
        public event Action CaptureRequested;

        public HotkeyWindow() { CreateHandle(new CreateParams { Caption = Title }); }

        public bool Register(int id, Keys key)
        {
            return Native.RegisterHotKey(Handle, id, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, (uint)key);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && Pressed != null) Pressed(m.WParam.ToInt32());
            if (m.Msg == WM_CAPTURE && CaptureRequested != null) CaptureRequested();
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            Native.UnregisterHotKey(Handle, TrayApp.Region);
            Native.UnregisterHotKey(Handle, TrayApp.FullScreen);
            DestroyHandle();
        }
    }

    sealed class TrayApp : ApplicationContext
    {
        public const int Region = 1, FullScreen = 2;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "WindowsCapture";

        readonly HotkeyWindow hotkeys = new HotkeyWindow();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer menuDelay = new System.Windows.Forms.Timer();
        readonly Icon icon;
        int pendingMode;
        bool busy;

        static string SaveFolder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Capture"); }
        }

        static string RunCommand { get { return "\"" + Application.ExecutablePath + "\""; } }

        public TrayApp()
        {
            icon = LoadIcon();
            var menu = new ContextMenuStrip();
            var region = new ToolStripMenuItem("영역 선택 캡처", null, delegate { CaptureAfterMenu(Region); });
            region.ShortcutKeyDisplayString = "Ctrl+Shift+1";
            var full = new ToolStripMenuItem("전체 화면 캡처", null, delegate { CaptureAfterMenu(FullScreen); });
            full.ShortcutKeyDisplayString = "Ctrl+Shift+2";
            var autoStart = new ToolStripMenuItem("윈도우 시작 시 자동 실행");
            autoStart.Click += delegate { ToggleAutoStart(); };
            menu.Items.Add(region);
            menu.Items.Add(full);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("저장 폴더 열기", null, delegate { OpenFolder(); });
            menu.Items.Add(autoStart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("종료", null, delegate { ExitThread(); });
            menu.Opening += delegate { autoStart.Checked = IsAutoStart(); };

            tray.Icon = icon;
            tray.Text = "Windows Capture";
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) CaptureAfterMenu(Region);
            };
            tray.Visible = true;

            // 메뉴가 화면에서 사라진 뒤 캡처한다.
            menuDelay.Interval = 250;
            menuDelay.Tick += delegate { menuDelay.Stop(); Capture(pendingMode); };

            hotkeys.Pressed += Capture;
            hotkeys.CaptureRequested += delegate { CaptureAfterMenu(Region); };
            string failed = "";
            if (!hotkeys.Register(Region, Keys.D1)) failed += "Ctrl+Shift+1 ";
            if (!hotkeys.Register(FullScreen, Keys.D2)) failed += "Ctrl+Shift+2 ";
            if (failed != "")
                Notify("다른 프로그램이 사용 중인 단축키: " + failed.Trim() + "\n트레이 메뉴로 캡처할 수 있습니다.", ToolTipIcon.Warning);
        }

        void CaptureAfterMenu(int mode)
        {
            pendingMode = mode;
            menuDelay.Stop();
            menuDelay.Start();
        }

        void Capture(int mode)
        {
            if (busy) return;
            busy = true;
            try
            {
                if (mode == FullScreen)
                {
                    using (var shot = Grab(Screen.FromPoint(Cursor.Position).Bounds))
                        if (Deliver(shot)) Notify("전체 화면을 저장하고 클립보드에 복사했습니다.", ToolTipIcon.Info);
                }
                else
                {
                    Rectangle bounds = SystemInformation.VirtualScreen;
                    using (var shot = Grab(bounds))
                    using (var overlay = new SelectionForm(shot, bounds))
                    {
                        if (overlay.ShowDialog() != DialogResult.OK) return;
                        using (var crop = shot.Clone(overlay.Selection, PixelFormat.Format32bppRgb))
                            Deliver(crop);
                    }
                }
            }
            catch (Exception ex)
            {
                Notify("캡처하지 못했습니다: " + ex.Message, ToolTipIcon.Error);
            }
            finally { busy = false; }
        }

        static Bitmap Grab(Rectangle bounds)
        {
            var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            try
            {
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                return bmp;
            }
            catch { bmp.Dispose(); throw; }
        }

        // 저장과 복사는 서로 독립적으로 시도한다. 한쪽이 실패해도 다른 쪽은 남는다.
        bool Deliver(Bitmap image)
        {
            string errors = "";
            try
            {
                Directory.CreateDirectory(SaveFolder);
                string name = "캡처_" + DateTime.Now.ToString("yyyy-MM-dd_HHmmss_fff") + ".png";
                image.Save(Path.Combine(SaveFolder, name), ImageFormat.Png);
            }
            catch (Exception ex) { errors += "파일 저장 실패: " + ex.Message + "\n"; }
            try
            {
                var data = new DataObject();
                data.SetImage(image);
                Clipboard.SetDataObject(data, true, 10, 50);
            }
            catch (Exception ex) { errors += "클립보드 복사 실패: " + ex.Message; }
            if (errors != "") Notify(errors.Trim(), ToolTipIcon.Error);
            return errors == "";
        }

        void Notify(string text, ToolTipIcon kind)
        {
            tray.ShowBalloonTip(2000, "Windows Capture", text, kind);
        }

        void OpenFolder()
        {
            try
            {
                Directory.CreateDirectory(SaveFolder);
                Process.Start("explorer.exe", "\"" + SaveFolder + "\"");
            }
            catch (Exception ex) { Notify("폴더를 열지 못했습니다: " + ex.Message, ToolTipIcon.Error); }
        }

        static bool IsAutoStart()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && string.Equals(key.GetValue(RunName) as string, RunCommand, StringComparison.OrdinalIgnoreCase);
        }

        void ToggleAutoStart()
        {
            try
            {
                bool on = IsAutoStart();
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) key.DeleteValue(RunName, false);
                    else key.SetValue(RunName, RunCommand);
                }
            }
            catch (Exception ex) { Notify("자동 실행 설정 실패: " + ex.Message, ToolTipIcon.Error); }
        }

        static Icon LoadIcon()
        {
            using (var stream = typeof(TrayApp).Assembly.GetManifestResourceStream("app.ico"))
                return new Icon(stream, SystemInformation.SmallIconSize);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tray.Visible = false;
                tray.Dispose();
                menuDelay.Dispose();
                hotkeys.Dispose();
                icon.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // 정지된 화면을 어둡게 깔고, 드래그한 영역만 원래 밝기로 보여준다.
    sealed class SelectionForm : Form
    {
        const int WM_DPICHANGED = 0x02E0;
        const int MinimumDrag = 4;
        readonly Bitmap bright, dimmed;
        readonly Rectangle screenBounds;
        readonly Font labelFont = new Font("Segoe UI", 16, GraphicsUnit.Pixel);
        Point start;
        bool dragging;

        public Rectangle Selection { get; private set; }

        public SelectionForm(Bitmap shot, Rectangle bounds)
        {
            screenBounds = bounds;
            bright = new Bitmap(shot.Width, shot.Height, PixelFormat.Format32bppPArgb);
            dimmed = new Bitmap(shot.Width, shot.Height, PixelFormat.Format32bppPArgb);
            var all = new Rectangle(Point.Empty, shot.Size);
            using (var g = Graphics.FromImage(bright)) g.DrawImage(shot, all, all, GraphicsUnit.Pixel);
            using (var g = Graphics.FromImage(dimmed))
            using (var shade = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
            {
                g.DrawImage(shot, all, all, GraphicsUnit.Pixel);
                g.FillRectangle(shade, all);
            }

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            Cursor = Cursors.Cross;
            Text = "영역 선택";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
            Bounds = bounds;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Bounds = screenBounds;
            Native.SetForegroundWindow(Handle);
            Activate();
        }

        protected override void WndProc(ref Message m)
        {
            // 배율이 다른 모니터에 걸쳐 있어도 크기를 바꾸지 않는다.
            if (m.Msg == WM_DPICHANGED) return;
            base.WndProc(ref m);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) DialogResult = DialogResult.Cancel;
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) DialogResult = DialogResult.Cancel;
            else if (e.Button == MouseButtons.Left)
            {
                start = e.Location;
                dragging = true;
                Select(e.Location);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging) Select(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !dragging) return;
            Select(e.Location);
            dragging = false;
            if (Selection.Width >= MinimumDrag && Selection.Height >= MinimumDrag)
                DialogResult = DialogResult.OK;
            else
            {
                // 실수로 클릭만 한 경우 다시 선택하게 한다.
                Selection = Rectangle.Empty;
                Invalidate();
            }
        }

        void Select(Point p)
        {
            Rectangle old = Selection;
            // 양 끝 픽셀을 포함해야 화면 가장자리까지 선택된다.
            var next = Rectangle.FromLTRB(Math.Min(start.X, p.X), Math.Min(start.Y, p.Y),
                Math.Max(start.X, p.X) + 1, Math.Max(start.Y, p.Y) + 1);
            next.Intersect(ClientRectangle);
            Selection = next;
            InvalidateSelection(old);
            InvalidateSelection(next);
        }

        void InvalidateSelection(Rectangle r)
        {
            if (r.IsEmpty) return;
            Invalidate(Rectangle.Inflate(r, 3, 3));
            Invalidate(LabelRect(r));
        }

        Rectangle LabelRect(Rectangle r)
        {
            const int w = 120, h = 26;
            // 라벨은 드래그 중인 모니터 안에 둔다.
            Rectangle area = Screen.FromPoint(new Point(r.X + screenBounds.X, r.Y + screenBounds.Y)).Bounds;
            area.Offset(-screenBounds.X, -screenBounds.Y);
            int y = r.Y - h - 6;
            if (y < area.Top) y = r.Y + 6;
            return new Rectangle(Math.Max(area.Left, Math.Min(r.X, area.Right - w)), y, w, h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Rectangle clip = e.ClipRectangle;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(dimmed, clip, clip, GraphicsUnit.Pixel);
            if (Selection.IsEmpty) return;

            Rectangle visible = Rectangle.Intersect(clip, Selection);
            if (!visible.IsEmpty) g.DrawImage(bright, visible, visible, GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            using (var pen = new Pen(Color.FromArgb(0, 120, 212), 2))
                g.DrawRectangle(pen, Selection.X - 1, Selection.Y - 1, Selection.Width + 2, Selection.Height + 2);

            Rectangle label = LabelRect(Selection);
            using (var back = new SolidBrush(Color.FromArgb(32, 32, 32))) g.FillRectangle(back, label);
            TextRenderer.DrawText(g, Selection.Width + " × " + Selection.Height, labelFont, label, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { bright.Dispose(); dimmed.Dispose(); labelFont.Dispose(); }
            base.Dispose(disposing);
        }
    }
}

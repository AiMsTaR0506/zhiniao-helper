using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace ZhiNiaoRunner.Neiqin;

public sealed class MainForm : Form
{
    // ---------- Apple 风格配色 ----------
    private static class Ui
    {
        public static readonly Color Bg = Color.FromArgb(245, 246, 248);
        public static readonly Color Card = Color.White;
        public static readonly Color Border = Color.FromArgb(230, 231, 235);
        public static readonly Color Text = Color.FromArgb(29, 29, 31);
        public static readonly Color Sub = Color.FromArgb(134, 134, 139);
        public static readonly Color Accent = Color.FromArgb(0, 113, 227);
        public static readonly Color AccentSoft = Color.FromArgb(232, 242, 254);
        public static readonly Color Green = Color.FromArgb(52, 199, 89);
        public static readonly Color Hover = Color.FromArgb(238, 239, 243);
        public static readonly Color Pressed = Color.FromArgb(226, 228, 234);

        public static Font F(float size, FontStyle style = FontStyle.Regular)
            => new("Microsoft YaHei UI", size, style);

        public static GraphicsPath Round(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ---------- 圆角胶囊按钮 ----------
    private sealed class ChipButton : Control
    {
        public bool Primary;
        public bool Toggle;
        public bool On = true;
        private bool _hover, _down;

        public ChipButton(string text, int width, bool primary = false)
        {
            Text = text;
            Primary = primary;
            Size = new Size(width, primary ? 32 : 30);
            Font = Ui.F(9.5f);
            ForeColor = Ui.Text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                   | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using var path = Ui.Round(r, Primary ? 9 : 8);

            if (Primary)
            {
                using var fill = new SolidBrush(_down ? Color.FromArgb(0, 96, 194) : _hover ? Color.FromArgb(0, 122, 240) : Ui.Accent);
                g.FillPath(fill, path);
                using var pen = new Pen(Color.FromArgb(0, 96, 194), 1f);
                g.DrawPath(pen, path);
            }
            else
            {
                var bg = _down ? Ui.Pressed : _hover ? Ui.Hover : Ui.Card;
                using var fill = new SolidBrush(bg);
                g.FillPath(fill, path);
                using var pen = new Pen(_hover ? Color.FromArgb(214, 216, 222) : Ui.Border, 1f);
                g.DrawPath(pen, path);
            }

            var color = Primary ? Color.White : (Toggle && !On ? Ui.Sub : Ui.Text);
            if (!Primary && Toggle && On) color = Ui.Accent;
            TextRenderer.DrawText(g, Text, Font,
                new Rectangle(0, 0, Width, Height + (Primary ? 2 : 1)), color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    // ---------- 圆角卡片容器 ----------
    private sealed class CardPanel : Panel
    {
        public bool Selected;
        public int Radius = 14;

        public CardPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                   | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Card;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? Ui.Bg);
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using var path = Ui.Round(r, Radius);
            using var fill = new SolidBrush(Ui.Card);
            g.FillPath(fill, path);
            using var pen = new Pen(Selected ? Ui.Accent : Ui.Border, Selected ? 1.6f : 1f);
            g.DrawPath(pen, path);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!Selected) return;
            // 未选中/选中只在边框体现，避免遮挡子控件
        }
    }

    private sealed class AccountView
    {
        public required IEngine Runner { get; init; }
        public required CardPanel Card { get; init; }
        public required WebView2 Web { get; init; }
        public required Panel Caption { get; init; }
        public required Label Head { get; init; }
        public required Label Sub2 { get; init; }
        public ChipButton Close = null!;
        public bool Initialized;
    }

    private readonly string[] _args;
    private readonly List<AccountView> _accounts = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2500 };

    private readonly Panel _content;
    private readonly Panel _header;
    private readonly Panel _toolbar;
    private readonly Panel _footer;

    private Label _histLabel = null!;
    private Label? _updTip;
    private FlowLayoutPanel _histFlow = null!;
    private readonly List<SavedAccount> _history = new();
    private ChipButton _autoBtn = null!;
    private ChipButton _updBtn = null!;
    private ChipButton _pauseBtn = null!;
    private Label _todayLabel = null!;
    private ChipButton _muteBtn = null!;
    private ChipButton _ncCourseBtn = null!, _ncPoolBtn = null!, _jbMapBtn = null!;
    private ChipButton _startAtBtn = null!;
    private Label _emptyHint = null!;
    private ChipButton _zoomBtn = null!;
    private ChipButton _exitFs = null!;
    private Panel _gLeft = null!, _gRight = null!, _gTop = null!, _gBottom = null!;
    private Panel _gTL = null!, _gTR = null!, _gBL = null!, _gBR = null!;
    private int _rzDir;
    private Point _rzStart;
    private Rectangle _rzBounds;

    private AccountView? _selected;
    private bool _fullscreen;
    private bool _allMuted = true;
    // 启动默认“暂停接管”：程序起来只登录、不自动刷课，等用户点「▶ 恢复接管」
    // （唯一的例外是跨过 0 点——那时会自动恢复，见 runner 的 DAY-ROLLOVER 逻辑）
    private bool _allAuto;
    private bool _searchAllSelfTest;
    private Rectangle _restoreBounds;

    private static string LogFile => Path.Combine(AppContext.BaseDirectory, "runner-nc.log");
    private static string StudyUrlFile => Path.Combine(AppContext.BaseDirectory, "last-nc-url.txt");

    // ---- Win32：无边框拖动 + 边缘缩放 ----
    private const int WM_NCHITTEST = 0x0084;
    private const int HTCLIENT = 1, HTCAPTION = 2;
    private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);

        if (m.Msg == WM_HOTKEY && (int)m.WParam == HOTKEY_F11)
        {
            ToggleFullscreen();
            return;
        }

        if (m.Msg == WM_HOTKEY && (int)m.WParam == HOTKEY_F9)
        {
            SetAutoAll(!_allAuto);
            return;
        }

        if (m.Msg != WM_NCHITTEST || _fullscreen || WindowState != FormWindowState.Normal) return;

        var p = PointToClient(new Point((short)(long)m.LParam, (short)((long)m.LParam >> 16)));
        var b = ClientSize;
        const int grip = 6;
        var left = p.X <= grip; var right = p.X >= b.Width - grip;
        var top = p.Y <= grip; var bottom = p.Y >= b.Height - grip;

        m.Result = left && top ? HTTOPLEFT : right && top ? HTTOPRIGHT
                 : left && bottom ? HTBOTTOMLEFT : right && bottom ? HTBOTTOMRIGHT
                 : left ? HTLEFT : right ? HTRIGHT : top ? HTTOP : bottom ? HTBOTTOM
                 : p.Y <= _header.Bottom ? HTCAPTION : HTCLIENT;
    }

    // ---- 拖动：子控件上按下时让系统按标题栏拖动 ----
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_F11 = 0x1001;
    private const int HOTKEY_F9 = 0x1002;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private bool _dragging;
    private Point _dragStart;
    private Point _dragOrigin;

    private void EnableDrag(Control c)
    {
        c.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _dragging = true;
            _dragStart = Cursor.Position;
            _dragOrigin = Location;
            c.Capture = true;
        };
        c.MouseMove += (_, e) =>
        {
            if (!_dragging) return;
            var cur = Cursor.Position;
            Location = new Point(_dragOrigin.X + cur.X - _dragStart.X, _dragOrigin.Y + cur.Y - _dragStart.Y);
        };
        c.MouseUp += (_, e) =>
        {
            if (!_dragging) return;
            _dragging = false;
            c.Capture = false;
        };
        c.MouseDoubleClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
            LayoutAccounts();
        };
    }
    public MainForm(string[] args)
    {
        _args = args;

        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.F11) { ToggleFullscreen(); e.Handled = true; return; }
            if (e.KeyCode == Keys.Escape && _fullscreen) { ToggleFullscreen(); e.Handled = true; return; }
            if (e.Control && e.KeyCode == Keys.N) { AddAccount(); e.Handled = true; return; }
            if (e.Control && e.KeyCode == Keys.W) { if (_selected is not null) RemoveAccount(_selected); e.Handled = true; return; }
            var idx = (int)e.KeyCode - (int)Keys.D1;
            if (idx is >= 0 and <= 8 && idx < _accounts.Count)
            {
                SelectAccount(_accounts[idx]);
                e.Handled = true;
            }
        };

        Text = "知鸟学习助手";
        Width = 1500;
        Height = 900;
        MinimumSize = new Size(980, 620);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Ui.Bg;
        DoubleBuffered = true;
        Padding = new Padding(6);

        _header = BuildHeader();
        _toolbar = BuildToolbar();
        _footer = BuildFooter();
        _content = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg, Padding = new Padding(14, 4, 14, 0) };
        _content.Resize += (_, _) => LayoutAccounts();
        _emptyHint = new Label
        {
            Dock = DockStyle.Fill,
            Text = "还没有账号\n点上方「＋ 添加账号」，选择内勤账号或外勤账号",
            Font = Ui.F(11.5f),
            ForeColor = Ui.Sub,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Transparent
        };
        _content.Controls.Add(_emptyHint);

        Controls.Add(_content);
        Controls.Add(_footer);
        Controls.Add(_toolbar);
        Controls.Add(_header);
        // 外圈 6px 由窗体自身接收命中测试，交给系统原生缩放（不再用 grip 面板）

        Load += OnFormLoad;
        FormClosing += (_, _) => { SaveHistory(); UnregisterHotKey(Handle, HOTKEY_F9); };
    }

    // ---------- 窗口四周可拖拽改大小的手柄 ----------
    private void BuildGrips()
    {
        Panel Make(Cursor cur, int dir)
        {
            var gp = new Panel { BackColor = Ui.Bg, Cursor = cur, TabStop = false };
            gp.MouseDown += (_, e) =>
            {
                if (e.Button != MouseButtons.Left || WindowState != FormWindowState.Normal) return;
                _rzDir = dir;
                _rzStart = Cursor.Position;
                _rzBounds = Bounds;
                gp.Capture = true;
            };
            gp.MouseMove += (_, _) =>
            {
                if (_rzDir == 0) return;
                var p2 = Cursor.Position;
                var dx = p2.X - _rzStart.X;
                var dy = p2.Y - _rzStart.Y;
                var l = _rzBounds.Left + ((_rzDir & 1) != 0 ? dx : 0);
                var t = _rzBounds.Top + ((_rzDir & 4) != 0 ? dy : 0);
                var r = _rzBounds.Right + ((_rzDir & 2) != 0 ? dx : 0);
                var b = _rzBounds.Bottom + ((_rzDir & 8) != 0 ? dy : 0);
                if (r - l < MinimumSize.Width) { if ((_rzDir & 1) != 0) l = r - MinimumSize.Width; else r = l + MinimumSize.Width; }
                if (b - t < MinimumSize.Height) { if ((_rzDir & 4) != 0) t = b - MinimumSize.Height; else b = t + MinimumSize.Height; }
                Bounds = new Rectangle(l, t, r - l, b - t);
            };
            gp.MouseUp += (_, _) =>
            {
                _rzDir = 0;
                gp.Capture = false;
                LayoutAccounts();
            };
            Controls.Add(gp);
            Controls.SetChildIndex(gp, 0);
            return gp;
        }

        _gLeft = Make(Cursors.SizeWE, 1);
        _gRight = Make(Cursors.SizeWE, 2);
        _gTop = Make(Cursors.SizeNS, 4);
        _gBottom = Make(Cursors.SizeNS, 8);
        _gTL = Make(Cursors.SizeNWSE, 1 | 4);
        _gTR = Make(Cursors.SizeNESW, 2 | 4);
        _gBL = Make(Cursors.SizeNESW, 1 | 8);
        _gBR = Make(Cursors.SizeNWSE, 2 | 8);

        Resize += (_, _) => LayoutGrips();
        LayoutGrips();
    }

    private void LayoutGrips()
    {
        if (_gLeft is null) return;
        const int w = 6;
        var b = ClientSize;
        var show = !_fullscreen && WindowState == FormWindowState.Normal;
        _gLeft.Visible = _gRight.Visible = _gTop.Visible = _gBottom.Visible = show;
        _gTL.Visible = _gTR.Visible = _gBL.Visible = _gBR.Visible = show;
        if (!show) return;
        _gLeft.Bounds = new Rectangle(0, w, w, Math.Max(0, b.Height - w * 2));
        _gRight.Bounds = new Rectangle(b.Width - w, w, w, Math.Max(0, b.Height - w * 2));
        _gTop.Bounds = new Rectangle(w, 0, Math.Max(0, b.Width - w * 2), w);
        _gBottom.Bounds = new Rectangle(w, b.Height - w, Math.Max(0, b.Width - w * 2), w);
        const int k = 10;
        _gTL.Bounds = new Rectangle(0, 0, k, k);
        _gTR.Bounds = new Rectangle(b.Width - k, 0, k, k);
        _gBL.Bounds = new Rectangle(0, b.Height - k, k, k);
        _gBR.Bounds = new Rectangle(b.Width - k, b.Height - k, k, k);
        _gLeft.BringToFront(); _gRight.BringToFront(); _gTop.BringToFront(); _gBottom.BringToFront();
        _gTL.BringToFront(); _gTR.BringToFront(); _gBL.BringToFront(); _gBR.BringToFront();
    }
    // ---------- 顶部标题栏 ----------
    private Panel BuildHeader()
    {
        var p = new Panel { Dock = DockStyle.Top, Height = 54, BackColor = Ui.Bg };

        var title = new Label
        {
            Text = "知鸟学习助手",
            Font = Ui.F(12.5f, FontStyle.Bold),
            ForeColor = Ui.Text,
            AutoSize = true,
            Location = new Point(86, 16),
            BackColor = Color.Transparent
        };
        p.Controls.Add(title);

        var sub = new Label
        {
            Text = "内勤学时 · 外勤合规课 · 二合一",
            Font = Ui.F(8.5f),
            ForeColor = Ui.Sub,
            AutoSize = true,
            Location = new Point(200, 24),
            BackColor = Color.Transparent
        };
        p.Controls.Add(sub);

        void Dot(int x, Color c, Action act)
        {
            var d = new Panel { Size = new Size(13, 13), Location = new Point(x, 20), BackColor = Color.Transparent, Cursor = Cursors.Hand };
            d.Paint += (_, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var b = new SolidBrush(c);
                e.Graphics.FillEllipse(b, 0, 0, 12, 12);
            };
            d.Click += (_, _) => act();
            p.Controls.Add(d);
        }
        Dot(18, Color.FromArgb(255, 95, 87), () => Close());
        Dot(40, Color.FromArgb(254, 188, 46), () => WindowState = FormWindowState.Minimized);
        Dot(62, Color.FromArgb(40, 200, 64), () =>
        {
            WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
            LayoutAccounts();
        });

        _zoomBtn = new ChipButton("全屏", 74) { Toggle = true, On = false };
        _zoomBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _zoomBtn.Location = new Point(Width - 88, 12);
        _zoomBtn.Click += (_, _) => ToggleFullscreen();
        p.Controls.Add(_zoomBtn);
        p.Resize += (_, _) => _zoomBtn.Location = new Point(p.Width - 88, 12);

        EnableDrag(p);
        EnableDrag(title);
        EnableDrag(sub);

        return p;
    }

    // ---------- 工具条 ----------
    private Panel BuildToolbar()
    {
        var p = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = Ui.Bg, Padding = new Padding(14, 6, 14, 4) };
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };
        p.Controls.Add(flow);

        ChipButton Btn(string text, Action act, int width = 0, bool primary = false)
        {
            var b = new ChipButton(text, width > 0 ? width : TextRenderer.MeasureText(text, Ui.F(9.5f)).Width + 26, primary);
            b.Margin = new Padding(0, 0, 8, 0);
            b.Click += (_, _) =>
            {
                try { act(); }
                catch (Exception ex) { Log("UI-ERR " + ex.Message); }
            };
            flow.Controls.Add(b);
            return b;
        }

        // 导航小按钮
        Btn("‹", () => { if (Sel()?.Web.CoreWebView2?.CanGoBack == true) Sel()!.Web.CoreWebView2.GoBack(); }, 34);
        Btn("›", () => { if (Sel()?.Web.CoreWebView2?.CanGoForward == true) Sel()!.Web.CoreWebView2.GoForward(); }, 34);
        Btn("⟳", () => Sel()?.Web.CoreWebView2?.Reload(), 34);

        _ncCourseBtn = Btn("课程中心", () => Sel()?.Navigate(AccountRunner.PortalRoot + AccountRunner.CourseRoute));
        _ncPoolBtn = Btn("全局搜索课程", () =>
        {
            SetAutoAll(false);                 // 先停刷课（手动接管）
            Sel()?.SearchAllCourses();         // 再挨个关键词搜课，搜完写盘
        });
        _updBtn = Btn($"检查更新 v{Updater.CurrentText}", () => _ = UpdateFlowAsync(true));
        _jbMapBtn = Btn("学习地图", () => Sel()?.Navigate(ZhiNiaoRunner.Junior.AccountRunner.PortalRoot + ZhiNiaoRunner.Junior.AccountRunner.MapRoute));

        // 每天几点自动开始学习（默认 00:00，到点自动开学，暂停接管也挡不住）
        _startAtBtn = Btn($"开学 {AccountRunner.StartModeText}", () =>
        {
            var pick = StartAtDialog.Prompt(this, AccountRunner.StartAtText, AccountRunner.RandomMode);
            if (pick is null) return;
            if (!AccountRunner.TrySetStartAt(pick.Time, pick.Random, out var err))
            {
                Log("START-AT-FAIL " + err);
                return;
            }
            _startAtBtn.Text = $"开学 {AccountRunner.StartModeText}";
            _startAtBtn.Invalidate();
            Log(pick.Random
                ? $"START-AT 开学改为随机时间（{AccountRunner.StartAtText} 起 0–30 分钟内）"
                : $"START-AT 开学时间设为 {AccountRunner.StartAtText}，每天固定开始");
        });

        // 更新提示（默认隐藏，发现新版 / 下载完成时冒出来）
        _updTip = new Label
        {
            AutoSize = true,
            Visible = false,
            ForeColor = Color.FromArgb(0xB4, 0x5F, 0x06),
            Font = Ui.F(9f),
            Margin = new Padding(2, 9, 10, 0)
        };
        flow.Controls.Add(_updTip);

        _muteBtn = Btn(_allMuted ? "🔇 全部静音" : "🔊 全部有声", () =>
        {
            _allMuted = !_allMuted;
            _muteBtn.Text = _allMuted ? "🔇 全部静音" : "🔊 全部有声";
            _muteBtn.Toggle = true; _muteBtn.On = _allMuted;
            _muteBtn.Invalidate();
            Log("MUTE-ALL " + (_allMuted ? "ON" : "OFF"));
            foreach (var a in _accounts) _ = a.Runner.SetMutedAsync(_allMuted);
        });
        _muteBtn.Toggle = true; _muteBtn.On = _allMuted;

        _autoBtn = Btn(_allAuto ? "自动切换：开" : "自动切换：关", () => SetAutoAll(!_allAuto));
        _autoBtn.Toggle = true; _autoBtn.On = _allAuto;

        _pauseBtn = Btn(_allAuto ? "⏸ 暂停接管" : "▶ 恢复接管", () => SetAutoAll(!_allAuto), 0, primary: true);
        _pauseBtn.Toggle = true; _pauseBtn.On = !_allAuto;

        Btn("＋ 添加账号", AddAccount, 0, primary: true);

        Btn("✕ 关闭账号", () =>
        {
            if (_selected is not null) RemoveAccount(_selected);
        });

        Btn("退出程序", () => Close());

        EnableDrag(p);
        EnableDrag(flow);

        return p;
    }

    // ---------- 底部条：历史登录账号 ----------
    private Panel BuildFooter()
    {
        var p = new Panel { Dock = DockStyle.Bottom, Height = 44, BackColor = Ui.Bg, Padding = new Padding(14, 6, 14, 6) };

        _histLabel = new Label
        {
            Text = "历史账号",
            Font = Ui.F(9f),
            ForeColor = Ui.Sub,
            AutoSize = false,
            Width = 62,
            Height = 30,
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.Transparent,
            Location = new Point(14, 7)
        };
        p.Controls.Add(_histLabel);

        _histFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoScroll = true,
            BackColor = Color.Transparent,
            Location = new Point(82, 4),
            Height = 36
        };
        p.Controls.Add(_histFlow);

        var right = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Width = 624,
            Height = 34,
            BackColor = Color.Transparent,
            Location = new Point(p.Width - 638, 5)
        };
        _exitFs = new ChipButton("退出全屏", 88, true) { Margin = new Padding(0, 0, 8, 0), Visible = false };
        _exitFs.Click += (_, _) => ToggleFullscreen();
        right.Controls.Add(_exitFs);

        var clear = new ChipButton("清除登录信息", 116) { Margin = new Padding(0, 0, 8, 0) };
        clear.Click += (_, _) => ClearLogins();
        right.Controls.Add(clear);

        _todayLabel = new Label
        {
            Text = "今日 0/200 积分",
            Font = Ui.F(9f, FontStyle.Bold),
            ForeColor = Ui.Accent,
            AutoSize = false,
            Width = 400,
            Height = 30,
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Color.Transparent
        };
        right.Controls.Add(_todayLabel);

        var hint = new Label
        {
            Text = "1~9 切号 · F11 全屏",
            Font = Ui.F(8.5f),
            ForeColor = Ui.Sub,
            AutoSize = false,
            Width = 134,
            Height = 30,
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Color.Transparent
        };
        right.Controls.Add(hint);
        p.Controls.Add(right);

        p.Resize += (_, _) => LayoutFooter(p, right);
        LayoutFooter(p, right);

        EnableDrag(p);
        EnableDrag(_histLabel);
        _timer.Tick += OnTick;
        return p;
    }

    private void LayoutFooter(Panel p, FlowLayoutPanel right)
    {
        right.Left = p.Width - right.Width - 6;
        var w = right.Left - 82 - 10;
        _histFlow.Bounds = new Rectangle(82, 4, Math.Max(80, w), p.Height - 8);
    }

    // ---------- 历史账号存储（accounts.json） ----------
    private sealed class SavedAccount
    {
        public string Dir { get; set; } = "";
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
        public DateTime LastSeen { get; set; }
        public bool Junior { get; set; }
    }

    private static string HistoryFile => Path.Combine(AppContext.BaseDirectory, "accounts-nc.json");

    private void LoadHistory()
    {
        _history.Clear();
        try
        {
            if (!File.Exists(HistoryFile)) return;
            var list = JsonSerializer.Deserialize<List<SavedAccount>>(File.ReadAllText(HistoryFile));
            if (list is not null)
            {
                foreach (var e in list)
                    if (!string.IsNullOrEmpty(e.Url) && e.Url.Contains("/login")) e.Url = "";
                _history.AddRange(list);
            }
        }
        catch (Exception ex) { Log("HIST-LOAD-ERR " + ex.Message); }
    }

    private void SaveHistory()
    {
        try
        {
            File.WriteAllText(HistoryFile, JsonSerializer.Serialize(_history,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log("HIST-SAVE-ERR " + ex.Message); }
    }

    private void RememberAccount(IEngine runner, bool save)
    {
        var dir = Path.GetFileName(runner.CacheDir);
        var e = _history.FirstOrDefault(x => string.Equals(x.Dir, dir, StringComparison.OrdinalIgnoreCase));
        if (e is null)
        {
            e = new SavedAccount { Dir = dir };
            _history.Add(e);
        }
        e.Junior = runner.IsJunior;
        if (!string.IsNullOrEmpty(runner.Nick)) e.Name = runner.Nick;
        var u = runner.CurrentUrl;
        if (u.Contains("zhi-niao") && !u.Contains("/login")) e.Url = u;
        e.LastSeen = DateTime.Now;
        if (save) SaveHistory();
    }

    private void ForgetAccount(string dir)
    {
        _history.RemoveAll(x => string.Equals(x.Dir, dir, StringComparison.OrdinalIgnoreCase));
        SaveHistory();
        RefreshHistory();
    }

    private void RefreshHistory()
    {
        if (_histFlow is null) return;
        _histFlow.SuspendLayout();
        foreach (Control c in _histFlow.Controls) c.Dispose();
        _histFlow.Controls.Clear();

        foreach (var e in _history.OrderByDescending(x => x.LastSeen).ToList())
        {
            var open = _accounts.FirstOrDefault(a =>
                string.Equals(Path.GetFileName(a.Runner.CacheDir), e.Dir, StringComparison.OrdinalIgnoreCase));
            // 没登录前还没有昵称，用「内勤N / 外勤N」兜底，别显示 profile-jb 这种目录名
            var jr = e.Junior || e.Dir.StartsWith("profile-jb", StringComparison.OrdinalIgnoreCase);
            var label = string.IsNullOrEmpty(e.Name)
                ? (jr ? "外勤" : "内勤") + SlotOfDir(e.Dir, jr)
                : e.Name;
            var isCur = open is not null && open == _selected;
            var chip = new ChipButton(open is not null ? (isCur ? "● " + label : label) : label, 92, isCur)
            {
                Margin = new Padding(0, 0, 6, 0),
                Tag = e.Dir
            };
            var tip = new ToolTip();
            tip.SetToolTip(chip, open is not null
                ? "已在运行，点击切到这个账号"
                : $"点击用已保存的登录状态打开「{label}」\n右键：从列表移除");
            chip.Click += (_, _) => OpenSavedAccount(e.Dir);
            chip.MouseUp += (_, me) =>
            {
                if (me.Button != MouseButtons.Right) return;
                var running = _accounts.FirstOrDefault(a =>
                    string.Equals(Path.GetFileName(a.Runner.CacheDir), e.Dir, StringComparison.OrdinalIgnoreCase));
                if (running is not null) return;
                ForgetAccount(e.Dir);
            };
            _histFlow.Controls.Add(chip);
        }
        _histFlow.ResumeLayout();
    }

    private void OpenSavedAccount(string dir)
    {
        var open = _accounts.FirstOrDefault(a =>
            string.Equals(Path.GetFileName(a.Runner.CacheDir), dir, StringComparison.OrdinalIgnoreCase));
        if (open is not null)
        {
            SelectAccount(open);
            return;
        }

        var e = _history.FirstOrDefault(x => string.Equals(x.Dir, dir, StringComparison.OrdinalIgnoreCase));
        var url = e is not null && !string.IsNullOrEmpty(e.Url) ? e.Url : ReadSavedStudyUrl();
        AddAccountCore(selectIt: true, startUrl: url, dirOverride: dir);
        LayoutAccounts();
        RefreshHistory();
    }


    private static int SlotOfDir(string dirName, bool junior)
    {
        var t = Path.GetFileName(dirName.Trim());
        var pre = junior ? "profile-jb" : "profile";
        if (t.Equals(pre, StringComparison.OrdinalIgnoreCase)) return 1;
        if (t.StartsWith(pre + "-", StringComparison.OrdinalIgnoreCase))
        {
            var s = t[(pre.Length + 1)..];
            if (int.TryParse(s, out var k) && k >= 1) return k;
        }
        return 1;
    }

    // ---------- 清除登录信息（可以只清其中一个账号） ----------
    private void ClearLogins()
    {
        // 打开中的账号 + 历史里没打开的，按 profile 目录去重后列出来挑
        var items = new List<ClearLoginDialog.Item>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 历史里存的是真实昵称（袁航 / 贾会娜），打开中的账号只有槽位名（内勤1），优先用昵称
        string NameOf(string dir, string fallback)
        {
            var hit = _history.FirstOrDefault(h => string.Equals(h.Dir, dir, StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrWhiteSpace(hit?.Name) ? fallback : hit!.Name;
        }

        foreach (var a in _accounts)
        {
            var dir = Path.GetFileName(a.Runner.CacheDir);
            if (string.IsNullOrEmpty(dir) || !seen.Add(dir)) continue;
            items.Add(new ClearLoginDialog.Item(NameOf(dir, string.IsNullOrWhiteSpace(a.Runner.Name) ? dir : a.Runner.Name), dir, true));
        }
        foreach (var h in _history.OrderByDescending(x => x.LastSeen))
        {
            if (string.IsNullOrEmpty(h.Dir) || !seen.Add(h.Dir)) continue;
            items.Add(new ClearLoginDialog.Item(string.IsNullOrWhiteSpace(h.Name) ? h.Dir : h.Name, h.Dir, false));
        }
        if (items.Count == 0) return;

        var picked = ClearLoginDialog.Prompt(this, items);
        if (picked is null) return;

        var dirs = picked.Select(p => p.Dir).ToList();
        var allGone = dirs.Count >= items.Count;   // 全选 = 和以前一键清空同一个效果
        ClearLoginDirs(dirs, allGone);
    }

    /// <summary>真正执行清除：关掉占用的账号 → 从历史里摘掉 → 删 profile 目录。</summary>
    private void ClearLoginDirs(List<string> dirs, bool allGone)
    {
        // 先把正在用这些目录的账号关掉（RemoveAccount 只摘卡片，不动目录）
        foreach (var a in _accounts.ToList())
        {
            var d = Path.GetFileName(a.Runner.CacheDir);
            if (dirs.Any(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase))) RemoveAccount(a);
        }

        _history.RemoveAll(h => dirs.Any(x => string.Equals(x, h.Dir, StringComparison.OrdinalIgnoreCase)));
        SaveHistory();

        var failed = 0;
        foreach (var d in dirs)
        {
            var full = Path.Combine(AppContext.BaseDirectory, d);
            var gone = false;
            // 浏览器进程退干净要一点时间，profile 被占着删不掉，多试几轮
            for (var i = 0; i < 20; i++)
            {
                try { if (Directory.Exists(full)) Directory.Delete(full, true); } catch { }
                if (!Directory.Exists(full)) { gone = true; break; }
                System.Threading.Thread.Sleep(300);
            }
            if (!gone) failed++;
        }
        if (allGone) try { if (File.Exists(StudyUrlFile)) File.Delete(StudyUrlFile); } catch { }

        Log($"CLEAR-LOGIN dirs={string.Join(",", dirs)} failed={failed}");
        RefreshHistory();
        LayoutAccounts();
        UpdateEmptyHint();

        if (failed > 0)
        {
            MessageBox.Show(this,
                $"{failed} 个账号的缓存没删干净（浏览器进程可能还占着文件）。\n" +
                "账号已经从列表移除，等会儿到程序目录里把对应的 profile 文件夹手动删掉就行。",
                "清除登录信息", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        if (_accounts.Count == 0)
        {
            _selected = null;
            Text = "知鸟学习助手";
            AddAccount();
        }
        else if (_selected is null) SelectAccount(_accounts[0]);
    }

    private IEngine? Sel() => _selected?.Runner;

    private void OnFormLoad(object? sender, EventArgs e)
    {
        LoadHistory();
        RefreshHistory();

        // 内勤版：启动统一进课程中心，由引擎自己挑“未学”的课，不再恢复上次那门（避免重学已学课程）
        var startUrl = (string?)null;
        var count = 1;
        var accArg = GetArg("--accounts");
        if (accArg is not null && int.TryParse(accArg, out var cn)) count = Math.Max(1, Math.Min(16, cn));

        // 上次用的账号自动恢复；一条历史都没有时不擅自建号，等用户点「＋ 添加账号」选类型
        var last = _history.Where(h => !string.IsNullOrEmpty(h.Url)).OrderByDescending(h => h.LastSeen).FirstOrDefault()
                   ?? _history.OrderByDescending(h => h.LastSeen).FirstOrDefault();
        if (_history.Count > 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (i == 0 && last is not null)
                    AddAccountCore(selectIt: true, startUrl: startUrl, dirOverride: last.Dir);
                else
                    AddAccountCore(selectIt: i == 0, startUrl);
            }
        }
        else
        {
            Log("首次启动，无历史账号，等待手动添加");
        }
        RefreshHistory();

        LayoutAccounts();
        ApplyModeUi();
        UpdateEmptyHint();
        Shown += (_, _) => LayoutAccounts();
        Resize += (_, _) => LayoutAccounts();

        _timer.Start();
        RegisterHotKey(Handle, HOTKEY_F9, 0, 0x78);   // F9：暂停/继续自动学习（随时手动接管）
        Log($"===== 启动，账号数={_accounts.Count}，版本 v{Updater.CurrentText}");
        _ = UpdateFlowAsync(false);                   // 45 秒后静默查 GitHub 有没有新版

        // 自检：ZHINIAO_SELFTEST_CLEAR=profile-2 时，启动 8 秒后直接走一遍“只清一个”的逻辑（发布版里的隐藏开关）
        var selfClear = Environment.GetEnvironmentVariable("ZHINIAO_SELFTEST_CLEAR");
        if (!string.IsNullOrWhiteSpace(selfClear))
        {
            var st = new System.Windows.Forms.Timer { Interval = 8000 };
            st.Tick += (_, _) =>
            {
                st.Stop();
                st.Dispose();
                var dirs = selfClear.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                Log("SELFTEST-CLEAR " + string.Join(",", dirs));
                ClearLoginDirs(dirs, false);
            };
            st.Start();
        }
    }

    /// <summary>查 GitHub Releases：有新版就后台下好，下次启动自动换；手动点按钮则立即应用重启。</summary>
    private async Task UpdateFlowAsync(bool manual)
    {
        try
        {
            if (Updater.PendingReady)
            {
                Log($"UPD-APPLY 新版已就绪，重启替换（当前 v{Updater.CurrentText}）");
                Updater.SwapAndRestart();
                await Task.Delay(300);
                Application.Exit();
                return;
            }
            if (!manual) await Task.Delay(TimeSpan.FromSeconds(45));
            Log(manual ? "UPD-CHECK 手动检查更新" : "UPD-CHECK 启动自动检查更新");
            var r = await Updater.CheckAsync();
            if (!r.Ok) { Log("UPD-CHECK-FAIL " + r.Error); return; }
            if (!r.HasNew) { Log($"UPD-LATEST 已是最新 v{Updater.CurrentText}（远端 {r.Version}）"); return; }
            Log($"UPD-FOUND 发现新版 v{r.Version}（当前 v{Updater.CurrentText}），开始下载");
            Tip($"发现新版 v{r.Version}，后台下载中…");
            if (_updBtn is not null) { _updBtn.Text = $"下载中 v{r.Version}"; _updBtn.Invalidate(); }
            if (!await Updater.DownloadAsync(r.Url, r.Size, Log))
            {
                Log("UPD-DL-FAIL 下载失败，下次启动再试");
                Tip($"新版 v{r.Version} 下载失败，下次启动重试");
                if (_updBtn is not null) { _updBtn.Text = $"检查更新 v{Updater.CurrentText}"; _updBtn.Invalidate(); }
                return;
            }
            Log($"UPD-READY 新版 v{r.Version} 已下载，下次启动自动替换；点「检查更新」可立即重启");
            if (_updBtn is not null) { _updBtn.Text = $"重启更新 v{r.Version}"; _updBtn.Invalidate(); }
            Tip($"新版 v{r.Version} 已下载，重启后生效");

            // 下完就当面问一句，省得用户不知道要重启
            var ask = MessageBox.Show(this,
                $"新版 v{r.Version} 已经下载完成。\r\n\r\n现在重启软件并更新吗？\r\n（选“否”也可以，下次打开时会自动变成新版）",
                "有新版本", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1);
            if (ask == DialogResult.Yes)
            {
                Log($"UPD-APPLY 用户确认重启更新到 v{r.Version}");
                Updater.SwapAndRestart();
                await Task.Delay(300);
                Application.Exit();
            }
            else Log("UPD-LATER 用户选择稍后重启，新版本下次启动生效");
        }
        catch (Exception ex) { Log("UPD-ERR " + ex.Message); }
    }

    private void Tip(string s)
    {
        if (_updTip is null) return;
        try
        {
            _updTip.Text = s;
            _updTip.Visible = !string.IsNullOrEmpty(s);
            _updTip.Parent?.PerformLayout();
        }
        catch { }
    }

    private static string? ReadSavedStudyUrl()
    {
        try
        {
            if (!File.Exists(StudyUrlFile)) return null;
            var s = File.ReadAllText(StudyUrlFile).Trim();
            return s.Contains("studyDetail") || s.Contains("courseDetail") ? s : null;
        }
        catch { return null; }
    }

    private void AddAccount()
    {
        var junior = ModeAsk.Show(this);
        if (junior is null) return;
        AddAccountCore(selectIt: true, startUrl: junior == true ? null : ReadSavedStudyUrl(), juniorOverride: junior);
        LayoutAccounts();
    }

    private void RemoveAccount(AccountView view)
    {
        try
        {
            var idx = _accounts.IndexOf(view);
            if (idx < 0) return;
            _accounts.Remove(view);
            _content.Controls.Remove(view.Card);
            try { view.Web.Dispose(); } catch { }
            try { view.Card.Dispose(); } catch { }
            Log($"REMOVE {view.Runner.Name}");
        SaveHistory();
        RefreshHistory();

            if (_accounts.Count == 0)
            {
                _selected = null;
                UpdateEmptyHint();
                Text = "知鸟学习助手";
                return;
            }

            if (_selected == view) SelectAccount(_accounts[Math.Min(idx, _accounts.Count - 1)]);
            else LayoutAccounts();
        }
        catch (Exception ex) { Log("REMOVE-ERR " + ex.Message); }
    }

    private void AddAccountCore(bool selectIt, string? startUrl, string? dirOverride = null, bool? juniorOverride = null)
    {
        var junior = juniorOverride ?? (dirOverride is not null &&
            dirOverride.StartsWith("profile-jb", StringComparison.OrdinalIgnoreCase));
        // 账号1 沿用最早的登录态目录 profile，后续账号用 profile-2、profile-3…
        int n;
        string dir;
        if (dirOverride is not null)
        {
            n = SlotOfDir(dirOverride, junior);
            dir = Path.Combine(AppContext.BaseDirectory, dirOverride);
            if (_accounts.Any(a => string.Equals(a.Runner.CacheDir, dir, StringComparison.OrdinalIgnoreCase))) return;
        }
        else
        {
            n = 1;
            while (true)
            {
                var dirName = junior
                    ? (n == 1 ? "profile-jb" : $"profile-jb-{n}")
                    : (n == 1 ? "profile" : $"profile-{n}");
                dir = Path.Combine(AppContext.BaseDirectory, dirName);
                var busy = _accounts.Any(a => string.Equals(a.Runner.CacheDir, dir, StringComparison.OrdinalIgnoreCase))
                        || _history.Any(h => string.Equals(h.Dir, dirName, StringComparison.OrdinalIgnoreCase));
                if (!busy) break;
                n++;
            }
        }

        var label = junior ? $"外勤{n}" : $"内勤{n}";
        var runner = junior
            ? (IEngine)new ZhiNiaoRunner.Junior.AccountRunner(label, dir, 9322 + n, Log)
            : new ZhiNiaoRunner.Neiqin.AccountRunner(label, dir, 9222 + n, Log);

        var web = runner.Web;
        web.Dock = DockStyle.Fill;

        // 卡片：webview 铺满，底部一条说明条（放在 webview 下面，避免被 WebView2 的 HWND 遮住）
        var card = new CardPanel { BackColor = Ui.Card, Padding = new Padding(10) };
        card.Radius = 14;

        var caption = new Panel { Dock = DockStyle.Bottom, Height = 44, BackColor = Ui.Card };
        var head = new Label
        {
            Dock = DockStyle.Top,
            Height = 24,
            Text = label,
            Font = Ui.F(10f, FontStyle.Bold),
            ForeColor = Ui.Text,
            Padding = new Padding(2, 2, 2, 0),
            BackColor = Color.Transparent,
            AutoEllipsis = true,
            Cursor = Cursors.Hand
        };
        var sub2 = new Label
        {
            Dock = DockStyle.Fill,
            Text = "准备中",
            Font = Ui.F(8.5f),
            ForeColor = Ui.Sub,
            Padding = new Padding(2, 0, 2, 0),
            BackColor = Color.Transparent,
            AutoEllipsis = true
        };
        caption.Controls.Add(sub2);
        caption.Controls.Add(head);

        var close = new ChipButton("✕", 28, false) { Size = new Size(28, 24), Font = Ui.F(9f) };
        close.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        close.Location = new Point(caption.Width - 32, 4);
        caption.Controls.Add(close);
        caption.Resize += (_, _) => close.Location = new Point(caption.Width - 32, 4);

        card.Controls.Add(web);
        card.Controls.Add(caption);

        var view = new AccountView
        {
            Runner = runner, Card = card, Web = web, Caption = caption, Head = head, Sub2 = sub2, Close = close
        };
        _accounts.Add(view);

        close.Click += (_, _) => RemoveAccount(view);
        card.Click += (_, _) => SelectAccount(view);
        caption.Click += (_, _) => SelectAccount(view);
        EnableDrag(caption);
        head.Click += (_, _) => SelectAccount(view);
        sub2.Click += (_, _) => SelectAccount(view);
        web.Click += (_, _) => SelectAccount(view);

        _content.Controls.Add(card);

        runner.StatusChanged += () =>
        {
            head.Text = runner.Display;
            sub2.Text = Trim(runner.StatusText, 60);
            RememberAccount(runner, save: false);
        };
        runner.NameChanged += () =>
        {
            head.Text = runner.Display;
            RememberAccount(runner, save: true);
            RefreshHistory();
            if (view == _selected) Text = "知鸟学习助手 · " + runner.Display;
        };
        // 0 点跨天时把「暂停接管」强制恢复成自动，界面按钮跟着同步
        runner.AutoForcedOn += () =>
        {
            try { BeginInvoke(new Action(() => { if (!_allAuto) SetAutoAll(true); })); } catch { }
        };
        runner.TitleChanged += (_, t) =>
        {
            if (view == _selected) Text = $"知鸟学习助手 · {runner.Display} · {Trim(t, 50)}";
        };

        if (selectIt) SelectAccount(view, layout: false);
        UpdateEmptyHint();
        // 立刻落盘一条历史，避免没等到登录昵称就关程序导致账号丢失
        RememberAccount(runner, save: true);
        RefreshHistory();

        _ = InitAccountAsync(view, startUrl);
    }

    private async Task InitAccountAsync(AccountView view, string? startUrl)
    {
        try
        {
            await view.Runner.InitAsync(startUrl);
            view.Initialized = true;
            // 外勤（代理人）账号：登录成功就自动开始学习，不必再点「恢复接管」
            if (view.Runner.IsJunior && !_allAuto)
            {
                Log($"[{view.Runner.Name}] AUTO-START 外勤账号登录即自动开始学习");
                SetAutoAll(true);
            }
            view.Runner.Auto = _allAuto;
            await view.Runner.SetMutedAsync(_allMuted);
            // 自检开关：启动即跑一遍“停课 + 全局搜索课程”
            if (!_searchAllSelfTest && Environment.GetEnvironmentVariable("NEIQIN_SEARCH_ALL") == "1")
            {
                _searchAllSelfTest = true;
                SetAutoAll(false);
                view.Runner.SearchAllCourses();
            }
        }
        catch (Exception ex)
        {
            Log($"[{view.Runner.Name}] INIT-ERR {ex.Message}");
            view.Head.Text = view.Runner.Name + " · 初始化失败";
        }
    }

    private static string Trim(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    private void SelectAccount(AccountView view, bool layout = true)
    {
        _selected = view;
        foreach (var a in _accounts)
        {
            a.Card.Selected = a == view;
            a.Card.Invalidate();
            a.Caption.Height = a == view ? 44 : 30;
            a.Close.Visible = a == view;
        }
        Text = "知鸟学习助手 · " + view.Runner.Display;
        UpdateToday();
        ApplyModeUi();
        RefreshHistory();
        if (layout) LayoutAccounts();
    }

    private void LayoutAccounts()
    {
        if (_selected is null || _accounts.Count == 0) return;
        if (_content.Width < 100 || _content.Height < 100) return;

        var pad = 0;
        var dockW = _fullscreen ? 0 : Math.Min(340, Math.Max(210, _content.Width / 5));
        var inner = _content.DisplayRectangle;

        var stage = new Rectangle(inner.X, inner.Y, inner.Width - dockW - (dockW > 0 ? 14 : 0), inner.Height);
        _selected.Card.Bounds = stage;
        _selected.Caption.Height = 44;
        _selected.Head.Height = 24;
        _selected.Sub2.Visible = true;
        _selected.Card.BringToFront();
        try { _selected.Runner.Web.ZoomFactor = 1.0; } catch { }

        var others = _accounts.Where(a => a != _selected).ToList();
        if (others.Count > 0 && dockW > 0)
        {
            var gap = 12;
            var x = stage.Right + 14;
            var avail = inner.Height;
            var h = Math.Min(190, (avail - gap * (others.Count - 1)) / others.Count);
            h = Math.Max(110, h);
            for (var i = 0; i < others.Count; i++)
            {
                var top = inner.Y + i * (h + gap);
                if (top + h > inner.Bottom) break;
                others[i].Card.Bounds = new Rectangle(x, top, dockW, h);
                // 缩略窗按比例缩小页面（不是压扁布局），引擎在 CSS 坐标里照样能点准
                try { others[i].Runner.Web.ZoomFactor = 0.28; } catch { }
                // 缩略卡面积小：标题条压扁，隐藏状态行，避免文字跑到卡片外面
                others[i].Caption.Height = 28;
                others[i].Head.Height = 20;
                others[i].Sub2.Visible = false;
            }
        }
    }

    private void ToggleFullscreen()
    {
        _fullscreen = !_fullscreen;
        if (_fullscreen)
        {
            _restoreBounds = Bounds;
            WindowState = FormWindowState.Normal;
            Bounds = Screen.FromControl(this).Bounds;
            _header.Visible = false;
            _toolbar.Visible = false;
            _footer.Visible = true;
            _exitFs.Visible = true;
            RegisterHotKey(Handle, HOTKEY_F11, 0, 0x7A);
            _zoomBtn.Text = "还原";
            _zoomBtn.On = true;
        }
        else
        {
            Bounds = _restoreBounds;
            _header.Visible = true;
            _toolbar.Visible = true;
            _footer.Visible = true;
            _exitFs.Visible = false;
            UnregisterHotKey(Handle, HOTKEY_F11);
            _zoomBtn.Text = "全屏";
            _zoomBtn.On = false;
        }
        LayoutAccounts();
        LayoutGrips();
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        foreach (var a in _accounts.ToList())
        {
            if (!a.Initialized) continue;
            await a.Runner.TickAsync();
        }
        UpdateToday();
        // 轮询间隔也随机化：固定 2500ms 一秒不差最像脚本
        _timer.Interval = 2200 + Random.Shared.Next(0, 1100);
    }

    private void UpdateEmptyHint()
    {
        if (_emptyHint is null) return;
        _emptyHint.Visible = _accounts.Count == 0;
        if (_emptyHint.Visible) _emptyHint.BringToFront();
    }

    /// <summary>按当前账号类型显示/隐藏工具条按钮。</summary>
    private void ApplyModeUi()
    {
        if (_ncCourseBtn is null) return;
        var sel = _selected;
        var junior = sel?.Runner.IsJunior == true;
        _ncCourseBtn.Visible = sel is not null && !junior;
        _ncPoolBtn.Visible = sel is not null && !junior;
        _startAtBtn.Visible = sel is not null && !junior;
        _jbMapBtn.Visible = sel is not null && junior;
    }

    /// <summary>暂停/恢复自动学习。暂停后程序完全不操作页面，方便人工接管（F9 也能切换）。</summary>
    private void SetAutoAll(bool on)
    {
        _allAuto = on;
        _autoBtn.Text = on ? "自动切换：开" : "自动切换：关";
        _autoBtn.Toggle = true; _autoBtn.On = on;
        _autoBtn.Invalidate();
        _pauseBtn.Text = on ? "⏸ 暂停接管" : "▶ 恢复接管";
        _pauseBtn.Toggle = true; _pauseBtn.On = !on;
        _pauseBtn.Invalidate();
        foreach (var a in _accounts) a.Runner.Auto = on;
        Log(on ? "AUTO-ALL ON · 恢复自动学习" : "AUTO-ALL OFF · 已暂停，手动接管");
    }

    private void UpdateToday()
    {
        var r = Sel();
        if (_todayLabel is null) return;
        if (r is null) { _todayLabel.Text = ""; return; }
        if (r.IsJunior)
        {
            _todayLabel.Text = "外勤 · 合规课程 / 考试";
            _todayLabel.ForeColor = Ui.Accent;
            return;
        }
        var nc = r as ZhiNiaoRunner.Neiqin.AccountRunner;
        if (nc is null) return;
        var done = nc.TodayPoints >= nc.DailyTargetPoints;
        var pts = nc.MonthPoints >= 0 ? $" · 当月 {nc.MonthPoints:0.#}" : "";
        var blk = nc.BlacklistCount > 0 ? $" · 拉黑 {nc.BlacklistCount}" : "";
        _todayLabel.Text = $"今日 {nc.TodayPoints:0.#}/{nc.DailyTargetPoints:0} 积分 · 未学池 {nc.UnlearnedCount}{pts}{blk}";
        _todayLabel.ForeColor = done ? Ui.Green : Ui.Accent;
    }

    private string? GetArg(string name)
    {
        foreach (var a in _args)
        {
            if (a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return a[(name.Length + 1)..].Trim('"');
        }
        return null;
    }

    private static void Log(string msg)
    {
        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}";
            File.AppendAllText(LogFile, line);
        }
        catch { }
    }
}

























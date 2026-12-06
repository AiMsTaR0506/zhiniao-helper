using System.Drawing;
using System.Drawing.Drawing2D;

namespace ZhiNiaoRunner.Neiqin;

/// <summary>
/// 「开学时间」设置窗。和主界面同一套苹果风：无边框、圆角、白底、同一组配色和按钮样式。
/// 可选「定时学习」（每天固定时刻）或「随机时间」（每天 0 点后 0–30 分钟内随机）。
/// </summary>
internal sealed class StartAtDialog : Form
{
    // ---------- 与主界面完全一致的配色 ----------
    private static class U
    {
        public static readonly Color Card = Color.White;
        public static readonly Color Border = Color.FromArgb(230, 231, 235);
        public static readonly Color Text = Color.FromArgb(29, 29, 31);
        public static readonly Color Sub = Color.FromArgb(134, 134, 139);
        public static readonly Color Accent = Color.FromArgb(0, 113, 227);
        public static readonly Color AccentSoft = Color.FromArgb(232, 242, 254);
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

    /// <summary>用户的选择：是否随机 + 时间。</summary>
    public sealed record Pick(bool Random, string Time);

    // ---------- 圆角输入框（外壳自绘，里面放无边框 TextBox） ----------
    private sealed class Field : Panel
    {
        public readonly TextBox Edit;
        private bool _focus;

        public Field(string text)
        {
            Size = new Size(86, 46);
            BackColor = U.Card;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                   | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Edit = new TextBox
            {
                BorderStyle = BorderStyle.None,
                Font = U.F(16f),
                ForeColor = U.Text,
                BackColor = U.Card,
                TextAlign = HorizontalAlignment.Center,
                MaxLength = 2,
                Text = text,
                Bounds = new Rectangle(8, 12, Width - 16, 26)
            };
            Edit.Enter += (_, _) => { _focus = true; Invalidate(); };
            Edit.Leave += (_, _) => { _focus = false; Invalidate(); };
            Edit.KeyPress += (_, e) =>
            {
                if (!char.IsDigit(e.KeyChar) && !char.IsControl(e.KeyChar)) e.Handled = true;
            };
            Controls.Add(Edit);
            Click += (_, _) => Edit.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? U.Card);
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using var path = U.Round(r, 11);
            using var fill = new SolidBrush(U.Card);
            g.FillPath(fill, path);
            using var pen = new Pen(_focus ? U.Accent : U.Border, _focus ? 1.6f : 1f);
            g.DrawPath(pen, path);
        }
    }

    // ---------- 圆角按钮（同主界面胶囊按钮，带选中态） ----------
    private sealed class RoundButton : Control
    {
        public bool Primary;
        public bool Selected;
        private bool _hover, _down;

        public RoundButton(string text, int width, bool primary = false)
        {
            Text = text;
            Primary = primary;
            Size = new Size(width, primary ? 34 : 32);
            Font = U.F(9.5f);
            ForeColor = U.Text;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                   | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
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
            using var path = U.Round(r, Primary ? 9 : 8);
            Color color;
            if (Primary)
            {
                using var fill = new SolidBrush(_down ? Color.FromArgb(0, 96, 194) : _hover ? Color.FromArgb(0, 122, 240) : U.Accent);
                g.FillPath(fill, path);
                using var pen = new Pen(Color.FromArgb(0, 96, 194), 1f);
                g.DrawPath(pen, path);
                color = Color.White;
            }
            else if (Selected)
            {
                using var fill = new SolidBrush(U.AccentSoft);
                g.FillPath(fill, path);
                using var pen = new Pen(U.Accent, 1.4f);
                g.DrawPath(pen, path);
                color = U.Accent;
            }
            else
            {
                using var fill = new SolidBrush(_down ? U.Pressed : _hover ? U.Hover : U.Card);
                g.FillPath(fill, path);
                using var pen = new Pen(_hover ? Color.FromArgb(214, 216, 222) : U.Border, 1f);
                g.DrawPath(pen, path);
                color = U.Text;
            }
            TextRenderer.DrawText(g, Text, Font,
                new Rectangle(0, 0, Width, Height + (Primary ? 2 : 1)), color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    private readonly Field _hour, _minute;
    private readonly RoundButton _fixedBtn, _randomBtn;
    private readonly Label _tip;
    private bool _random;
    public Pick Result { get; private set; } = new(false, "00:00");

    private StartAtDialog(string current, bool random)
    {
        var hm = (current ?? "00:00").Split(':');
        var h = hm.Length > 0 && int.TryParse(hm[0], out var hv) ? Math.Clamp(hv, 0, 23) : 0;
        var m = hm.Length > 1 && int.TryParse(hm[1], out var mv) ? Math.Clamp(mv, 0, 59) : 0;
        _random = random;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        Text = "开学时间";
        ClientSize = new Size(408, 300);
        BackColor = U.Card;
        DoubleBuffered = true;
        KeyPreview = true;
        Font = U.F(9.5f);

        var title = new Label
        {
            Text = "开学时间",
            Font = U.F(12f, FontStyle.Bold),
            ForeColor = U.Text,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(24, 20)
        };

        var sub = new Label
        {
            Text = "到点自动开始学习，暂停接管也挡不住",
            Font = U.F(9f),
            ForeColor = U.Sub,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(24, 52)
        };

        _fixedBtn = new RoundButton("定时学习", 88) { Location = new Point(24, 92) };
        _randomBtn = new RoundButton("随机时间", 88) { Location = new Point(120, 92) };
        _fixedBtn.Click += (_, _) => SetMode(false);
        _randomBtn.Click += (_, _) => SetMode(true);

        _hour = new Field(h.ToString("00")) { Location = new Point(110, 152) };
        var colon = new Label
        {
            Text = ":",
            Font = U.F(16f),
            ForeColor = U.Sub,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(204, 164)
        };
        _minute = new Field(m.ToString("00")) { Location = new Point(224, 152) };

        _tip = new Label
        {
            Text = "",
            Font = U.F(8.5f),
            ForeColor = U.Sub,
            BackColor = Color.Transparent,
            AutoSize = false,
            Size = new Size(360, 20),
            Location = new Point(24, 212)
        };

        var cancel = new RoundButton("取消", 88) { Location = new Point(194, 250) };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        var ok = new RoundButton("保存", 96, primary: true) { Location = new Point(292, 249) };
        ok.Click += (_, _) => Accept();

        var close = new Label
        {
            Text = "✕",
            Font = U.F(11f),
            ForeColor = U.Sub,
            BackColor = Color.Transparent,
            AutoSize = false,
            Size = new Size(26, 26),
            TextAlign = ContentAlignment.MiddleCenter,
            Location = new Point(366, 14),
            Cursor = Cursors.Hand
        };
        close.MouseEnter += (_, _) => close.ForeColor = U.Text;
        close.MouseLeave += (_, _) => close.ForeColor = U.Sub;
        close.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        Controls.AddRange(new Control[] { title, sub, _fixedBtn, _randomBtn, _hour, colon, _minute, _tip, cancel, ok, close });

        SetMode(_random);

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { Accept(); e.Handled = true; }
            else if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };

        MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragStart(); };
        title.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragStart(); };
        sub.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragStart(); };

        _hour.Edit.GotFocus += (_, _) => _hour.Edit.SelectAll();
        _minute.Edit.GotFocus += (_, _) => _minute.Edit.SelectAll();
    }

    private void SetMode(bool random)
    {
        _random = random;
        _fixedBtn.Selected = !random;
        _randomBtn.Selected = random;
        _fixedBtn.Invalidate();
        _randomBtn.Invalidate();
        _tip.Text = random
            ? "每天 0 点后随机 0–30 分钟开始（同一天固定）"
            : "每天固定在这个时刻开始";
        _tip.Invalidate();
    }

    private Point _dragFrom;
    private bool _dragging;

    private void DragStart()
    {
        _dragging = true;
        _dragFrom = Cursor.Position;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        var now = Cursor.Position;
        Location = new Point(Location.X + now.X - _dragFrom.X, Location.Y + now.Y - _dragFrom.Y);
        _dragFrom = now;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _dragging = false;
        Capture = false;
        base.OnMouseUp(e);
    }

    private void Accept()
    {
        var h = int.TryParse(_hour.Edit.Text.Trim(), out var hv) ? Math.Clamp(hv, 0, 23) : 0;
        var m = int.TryParse(_minute.Edit.Text.Trim(), out var mv) ? Math.Clamp(mv, 0, 59) : 0;
        Result = new Pick(_random, $"{h:00}:{m:00}");
        DialogResult = DialogResult.OK;
        Close();
    }

    // 无边框 + 系统投影
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000;   // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        using var path = U.Round(new Rectangle(0, 0, Width, Height), 14);
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = U.Round(new Rectangle(0, 0, Width - 1, Height - 1), 14);
        using var pen = new Pen(U.Border, 1f);
        g.DrawPath(pen, path);
    }

    /// <summary>弹出设置窗；取消返回 null。</summary>
    public static Pick? Prompt(IWin32Window? owner, string current, bool random)
    {
        using var dlg = new StartAtDialog(current, random);
        if (owner is null) dlg.StartPosition = FormStartPosition.CenterScreen;
        var r = owner is null ? dlg.ShowDialog() : dlg.ShowDialog(owner);
        return r == DialogResult.OK ? dlg.Result : null;
    }
}
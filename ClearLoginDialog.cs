using System.Drawing;
using System.Drawing.Drawing2D;

namespace ZhiNiaoRunner.Neiqin;

/// <summary>
/// 「清除登录信息」选择窗：列出所有账号，可以只清其中一个，也可以全部清除。
/// 和主界面同一套苹果风：无边框圆角、白底、同一组配色和胶囊按钮。
/// </summary>
internal sealed class ClearLoginDialog : Form
{
    private static class U
    {
        public static readonly Color Card = Color.White;
        public static readonly Color Border = Color.FromArgb(230, 231, 235);
        public static readonly Color Text = Color.FromArgb(29, 29, 31);
        public static readonly Color Sub = Color.FromArgb(134, 134, 139);
        public static readonly Color Accent = Color.FromArgb(0, 113, 227);
        public static readonly Color AccentSoft = Color.FromArgb(232, 242, 254);
        public static readonly Color Danger = Color.FromArgb(214, 48, 49);
        public static readonly Color DangerSoft = Color.FromArgb(252, 236, 236);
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

    /// <summary>一个要显示的账号：名字、profile 目录名、是否正开着。</summary>
    public sealed record Item(string Name, string Dir, bool Open);

    private sealed class RoundButton : Control
    {
        public bool Primary;
        public bool Danger;
        public bool Selected;
        private bool _hover, _down;

        public RoundButton(string text, int width, bool primary = false, bool danger = false)
        {
            Text = text;
            Primary = primary;
            Danger = danger;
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
            else if (Selected || Danger)
            {
                using var fill = new SolidBrush(U.DangerSoft);
                g.FillPath(fill, path);
                using var pen = new Pen(U.Danger, 1.2f);
                g.DrawPath(pen, path);
                color = U.Danger;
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

    private sealed class Row : Panel
    {
        public readonly Item Item;
        public bool Marked;
        private readonly Label _name;
        private readonly Label _sub;
        private readonly RoundButton _btn;
        private bool _hover;

        public Row(Item it, int y, int width)
        {
            Item = it;
            Location = new Point(14, y);
            Size = new Size(width, 46);
            BackColor = U.Card;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                   | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);

            _name = new Label
            {
                Text = it.Name,
                Font = U.F(10f, FontStyle.Bold),
                ForeColor = U.Text,
                BackColor = Color.Transparent,
                AutoSize = false,
                Size = new Size(200, 20),
                Location = new Point(14, 6),
                TextAlign = ContentAlignment.MiddleLeft
            };
            _sub = new Label
            {
                Text = it.Dir + (it.Open ? " · 正在使用" : " · 已保存的登录"),
                Font = U.F(8.5f),
                ForeColor = U.Sub,
                BackColor = Color.Transparent,
                AutoSize = false,
                Size = new Size(240, 16),
                Location = new Point(14, 25),
                TextAlign = ContentAlignment.MiddleLeft
            };
            _btn = new RoundButton("清除", 68) { Location = new Point(width - 82, 7) };
            _btn.Click += (_, _) => Toggle();

            Controls.AddRange(new Control[] { _name, _sub, _btn });
            Click += (_, _) => Toggle();
            _name.Click += (_, _) => Toggle();
            _sub.Click += (_, _) => Toggle();
        }

        public void Toggle()
        {
            Marked = !Marked;
            _btn.Text = Marked ? "撤销" : "清除";
            _btn.Selected = Marked;
            _btn.Invalidate();
            Invalidate();
            Changed?.Invoke();
        }

        public event Action? Changed;

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(U.Card);
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using var path = U.Round(r, 10);
            using var fill = new SolidBrush(Marked ? U.DangerSoft : _hover ? U.Hover : U.Card);
            g.FillPath(fill, path);
            using var pen = new Pen(Marked ? Color.FromArgb(240, 190, 190) : U.Border, 1f);
            g.DrawPath(pen, path);
        }
    }

    private readonly List<Row> _rows = new();
    private readonly RoundButton _ok;
    private readonly Label _count;

    private ClearLoginDialog(List<Item> items)
    {
        var rows = Math.Max(1, items.Count);
        var height = 104 + rows * 50 + 76;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        Text = "清除登录信息";
        ClientSize = new Size(444, height);
        BackColor = U.Card;
        DoubleBuffered = true;
        KeyPreview = true;
        Font = U.F(9.5f);

        var title = new Label
        {
            Text = "清除登录信息",
            Font = U.F(12f, FontStyle.Bold),
            ForeColor = U.Text,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(24, 20)
        };
        var sub = new Label
        {
            Text = "只删本机保存的登录状态，平台上已学的进度不受影响",
            Font = U.F(9f),
            ForeColor = U.Sub,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(24, 52)
        };

        var y = 86;
        foreach (var it in items)
        {
            var row = new Row(it, y, ClientSize.Width - 28);
            row.Changed += UpdateCount;
            _rows.Add(row);
            Controls.Add(row);
            y += 50;
        }

        _count = new Label
        {
            Text = "",
            Font = U.F(8.5f),
            ForeColor = U.Sub,
            BackColor = Color.Transparent,
            AutoSize = false,
            Size = new Size(110, 20),
            Location = new Point(24, y + 9),
            TextAlign = ContentAlignment.MiddleLeft
        };

        var all = new RoundButton("全部清除", 80) { Location = new Point(140, y + 2) };
        all.Click += (_, _) =>
        {
            var any = _rows.Any(r => !r.Marked);
            foreach (var r in _rows) SetMark(r, any);
            UpdateCount();
        };

        var cancel = new RoundButton("取消", 76) { Location = new Point(246, y + 3) };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        _ok = new RoundButton("确定清除", 92, primary: true) { Location = new Point(328, y + 2) };
        _ok.Click += (_, _) => Accept();

        var close = new Label
        {
            Text = "✕",
            Font = U.F(11f),
            ForeColor = U.Sub,
            BackColor = Color.Transparent,
            AutoSize = false,
            Size = new Size(26, 26),
            TextAlign = ContentAlignment.MiddleCenter,
            Location = new Point(ClientSize.Width - 42, 14),
            Cursor = Cursors.Hand
        };
        close.MouseEnter += (_, _) => close.ForeColor = U.Text;
        close.MouseLeave += (_, _) => close.ForeColor = U.Sub;
        close.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        Controls.AddRange(new Control[] { title, sub, _count, all, cancel, _ok, close });

        UpdateCount();

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { Accept(); e.Handled = true; }
            else if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };

        MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragStart(); };
        title.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragStart(); };
        sub.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragStart(); };
    }

    private static void SetMark(Row r, bool mark)
    {
        if (r.Marked == mark) return;
        var btn = r.Controls.OfType<RoundButton>().FirstOrDefault();
        r.Marked = mark;
        if (btn is not null)
        {
            btn.Text = mark ? "撤销" : "清除";
            btn.Selected = mark;
            btn.Invalidate();
        }
        r.Invalidate();
    }

    private void UpdateCount()
    {
        var n = _rows.Count(r => r.Marked);
        _count.Text = n == 0 ? "还没选中任何账号" : $"已选 {n} 个账号";
        _count.ForeColor = n == 0 ? U.Sub : U.Danger;
        _count.Invalidate();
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
        var picked = _rows.Where(r => r.Marked).Select(r => r.Item).ToList();
        if (picked.Count == 0)
        {
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }
        Result.AddRange(picked);
        DialogResult = DialogResult.OK;
        Close();
    }

    public List<Item> Result { get; } = new();

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ClassStyle |= 0x00020000; return cp; }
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

    /// <summary>弹出选择窗；取消或没选中返回 null。</summary>
    public static List<Item>? Prompt(IWin32Window? owner, List<Item> items)
    {
        if (items.Count == 0) return null;
        using var dlg = new ClearLoginDialog(items);
        if (owner is null) dlg.StartPosition = FormStartPosition.CenterScreen;
        var r = owner is null ? dlg.ShowDialog() : dlg.ShowDialog(owner);
        return r == DialogResult.OK && dlg.Result.Count > 0 ? dlg.Result : null;
    }
}
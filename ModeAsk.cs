using System.Drawing.Drawing2D;

namespace ZhiNiaoRunner;

/// <summary>添加账号时先问一句：内勤账号，还是外勤账号。</summary>
internal static class ModeAsk
{
    private static readonly Color Bg = ColorTranslator.FromHtml("#F5F6F8");
    private static readonly Color Line = ColorTranslator.FromHtml("#E6E7EB");
    private static readonly Color Txt = ColorTranslator.FromHtml("#1D1D1F");
    private static readonly Color SubC = ColorTranslator.FromHtml("#86868B");
    private static readonly Color Accent = ColorTranslator.FromHtml("#0071E3");

    public static bool? Show(IWin32Window owner)
    {
        bool? result = null;

        var f = new Form
        {
            Text = "添加账号",
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(460, 250),
            BackColor = Bg,
            Padding = new Padding(1),
            ShowInTaskbar = false,
            KeyPreview = true
        };

        var root = new Panel { Dock = DockStyle.Fill, BackColor = Bg };
        root.Paint += (_, e) =>
        {
            using var pen = new Pen(Line);
            e.Graphics.DrawRectangle(pen, 0, 0, root.Width - 1, root.Height - 1);
        };
        f.Controls.Add(root);

        var title = new Label
        {
            Text = "添加什么类型的账号？",
            Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold),
            ForeColor = Txt,
            AutoSize = true,
            Location = new Point(24, 22),
            BackColor = Color.Transparent
        };
        root.Controls.Add(title);

        var sub = new Label
        {
            Text = "类型决定这个账号跑哪套引擎，后续不能改，可在底部历史里重开。",
            Font = new Font("Microsoft YaHei UI", 8.5f),
            ForeColor = SubC,
            AutoSize = true,
            Location = new Point(26, 52),
            BackColor = Color.Transparent
        };
        root.Controls.Add(sub);

        Panel Card(string big, string small, string icon, int x, Action act)
        {
            var p = new Panel { Size = new Size(200, 96), Location = new Point(x, 86), BackColor = Color.White, Cursor = Cursors.Hand };
            p.Paint += (_, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new Rectangle(0, 0, p.Width - 1, p.Height - 1);
                using var path = Round(r, 12);
                using var fill = new SolidBrush(Color.White);
                using var pen = new Pen(Line);
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
                using var f1 = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
                using var f2 = new Font("Microsoft YaHei UI", 8.5f);
                TextRenderer.DrawText(g, icon, new Font("Segoe UI Emoji", 14f), new Rectangle(12, 10, 40, 30), Txt, TextFormatFlags.Left);
                TextRenderer.DrawText(g, big, f1, new Rectangle(12, 42, 176, 22), Txt, TextFormatFlags.Left | TextFormatFlags.SingleLine);
                TextRenderer.DrawText(g, small, f2, new Rectangle(12, 64, 176, 20), SubC, TextFormatFlags.Left | TextFormatFlags.SingleLine);
            };
            var click = new MouseEventHandler((_, _) => act());
            p.MouseClick += click;
            foreach (Control c in p.Controls) c.MouseClick += click;
            root.Controls.Add(p);
            return p;
        }

        Card("内勤账号", "每日学时 · 自动刷课", "🏢", 24, () => { result = false; f.Close(); });
        Card("外勤账号", "合规课程 · 中级考试", "📘", 236, () => { result = true; f.Close(); });

        var cancel = new Label
        {
            Text = "取消",
            Font = new Font("Microsoft YaHei UI", 9f),
            ForeColor = SubC,
            AutoSize = false,
            Size = new Size(60, 26),
            Location = new Point(376, 206),
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand
        };
        cancel.Click += (_, _) => f.Close();
        root.Controls.Add(cancel);

        // 拖动 + Esc 取消
        var down = false; Point pt = Point.Empty;
        root.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { down = true; pt = e.Location; } };
        root.MouseMove += (_, e) => { if (down) f.Location = new Point(f.Left + e.X - pt.X, f.Top + e.Y - pt.Y); };
        root.MouseUp += (_, _) => down = false;
        f.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) f.Close(); };

        f.ShowDialog(owner);
        return result;
    }

    private static GraphicsPath Round(Rectangle r, int rad)
    {
        var p = new GraphicsPath();
        var d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

using System;
using System.Runtime.InteropServices;
using FanPilot.Core;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace FanPilot.UI;

/// <summary>Tray icon that shows the CPU temperature as a number, coloured by heat.</summary>
internal sealed class TrayIcon : IDisposable
{
    readonly WF.NotifyIcon icon;
    readonly WF.ToolStripMenuItem enabledItem, curveItem, fixedItem;
    IntPtr hIcon;
    string? lastKey;

    public event Action? OpenRequested;
    public event Action? ExitRequested;
    public event Action<ControlMode>? ModeRequested;
    public event Action<bool>? EnabledRequested;

    public TrayIcon()
    {
        var menu = new WF.ContextMenuStrip { Renderer = new DarkRenderer(), ShowImageMargin = false, ShowCheckMargin = true };
        menu.Items.Add(new WF.ToolStripMenuItem("Open FanPilot", null, (_, _) => OpenRequested?.Invoke()) { Font = new SD.Font(menu.Font, SD.FontStyle.Bold) });
        menu.Items.Add(new WF.ToolStripSeparator());
        enabledItem = new WF.ToolStripMenuItem("Fan control on", null, (_, _) => EnabledRequested?.Invoke(!enabledItem!.Checked));
        curveItem = new WF.ToolStripMenuItem("Fan curve", null, (_, _) => ModeRequested?.Invoke(ControlMode.Curve));
        fixedItem = new WF.ToolStripMenuItem("Fixed speed", null, (_, _) => ModeRequested?.Invoke(ControlMode.Fixed));
        menu.Items.Add(enabledItem);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add(curveItem);
        menu.Items.Add(fixedItem);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add(new WF.ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke()));
        foreach (WF.ToolStripItem item in menu.Items) item.ForeColor = SD.Color.FromArgb(0xE9, 0xEB, 0xEF);

        icon = new WF.NotifyIcon { ContextMenuStrip = menu, Text = "FanPilot", Visible = true };
        icon.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) OpenRequested?.Invoke(); };
        Render(null);
    }

    public void Update(int? cpu, int? gpu, ControlMode mode, bool enabled, string? problem)
    {
        string state = !enabled ? "ASUS auto" : mode == ControlMode.Fixed ? "Fixed speed" : "Fan curve";
        string text = problem != null
            ? $"FanPilot · {problem}"
            : $"FanPilot · CPU {cpu?.ToString() ?? "…"}° · GPU {gpu?.ToString() ?? "…"}°\n{state}";
        icon.Text = text.Length > 127 ? text[..127] : text;

        enabledItem.Checked = enabled;
        curveItem.Checked = mode != ControlMode.Fixed && problem == null;
        fixedItem.Checked = mode == ControlMode.Fixed && problem == null;
        enabledItem.Enabled = curveItem.Enabled = fixedItem.Enabled = problem == null;

        Render(cpu);
    }

    public void ShowHint(string title, string text) => icon.ShowBalloonTip(4000, title, text, WF.ToolTipIcon.None);

    void Render(int? temp)
    {
        string key = $"{temp}";
        if (key == lastKey) return;
        lastKey = key;

        var bg = temp == null ? SD.Color.FromArgb(0x3A, 0x40, 0x4D)
            : temp >= 88 ? SD.Color.FromArgb(0xF0, 0x54, 0x4C)
            : temp >= 70 ? SD.Color.FromArgb(0xF5, 0xA5, 0x24)
            : SD.Color.FromArgb(0x3C, 0xC8, 0xA0);
        var fg = temp == null ? SD.Color.FromArgb(0xE9, 0xEB, 0xEF) : SD.Color.FromArgb(0x12, 0x14, 0x18);

        using var bmp = new SD.Bitmap(32, 32);
        using (var g = SD.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = SD.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(SD.Color.Transparent);
            using (var path = RoundedRect(new SD.RectangleF(0, 0, 32, 32), 8))
            using (var b = new SD.SolidBrush(bg))
                g.FillPath(b, path);

            string s = temp?.ToString() ?? "…";
            float size = s.Length >= 3 ? 14 : 19;
            using var font = new SD.Font("Segoe UI", size, SD.FontStyle.Bold, SD.GraphicsUnit.Pixel);
            using var brush = new SD.SolidBrush(fg);
            using var fmt = new SD.StringFormat { Alignment = SD.StringAlignment.Center, LineAlignment = SD.StringAlignment.Center };
            g.DrawString(s, font, brush, new SD.RectangleF(0, 1, 32, 32), fmt);
        }

        var newHandle = bmp.GetHicon();
        var old = hIcon;
        icon.Icon = SD.Icon.FromHandle(newHandle);
        hIcon = newHandle;
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    static SD.Drawing2D.GraphicsPath RoundedRect(SD.RectangleF r, float radius)
    {
        float d = radius * 2;
        var p = new SD.Drawing2D.GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
        hIcon = IntPtr.Zero;
    }

    sealed class DarkRenderer : WF.ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderItemCheck(WF.ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            using var b = new SD.SolidBrush(SD.Color.FromArgb(0xF5, 0xA5, 0x24));
            e.Graphics.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.FillEllipse(b, r.X + r.Width / 2f - 3, r.Y + r.Height / 2f - 3, 6, 6);
        }
    }

    sealed class DarkColors : WF.ProfessionalColorTable
    {
        static readonly SD.Color Bg = SD.Color.FromArgb(0x1C, 0x20, 0x29);
        static readonly SD.Color Hover = SD.Color.FromArgb(0x27, 0x2C, 0x38);
        static readonly SD.Color Border = SD.Color.FromArgb(0x2E, 0x33, 0x40);
        public override SD.Color ToolStripDropDownBackground => Bg;
        public override SD.Color ImageMarginGradientBegin => Bg;
        public override SD.Color ImageMarginGradientMiddle => Bg;
        public override SD.Color ImageMarginGradientEnd => Bg;
        public override SD.Color MenuBorder => Border;
        public override SD.Color MenuItemBorder => Hover;
        public override SD.Color MenuItemSelected => Hover;
        public override SD.Color MenuItemSelectedGradientBegin => Hover;
        public override SD.Color MenuItemSelectedGradientEnd => Hover;
        public override SD.Color SeparatorDark => Border;
        public override SD.Color SeparatorLight => Bg;
        public override SD.Color CheckBackground => Bg;
        public override SD.Color CheckSelectedBackground => Hover;
        public override SD.Color CheckPressedBackground => Hover;
    }
}

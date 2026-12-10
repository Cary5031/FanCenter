using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using FanCenter.Core.Config;

namespace FanCenter.App.Infrastructure;

/// <summary>系統匣圖示與深色右鍵選單。</summary>
public sealed class TrayIcon : IDisposable
{
    private static readonly Color Background = Color.FromArgb(12, 23, 41);
    private static readonly Color Selected = Color.FromArgb(16, 48, 70);
    private static readonly Color Border = Color.FromArgb(31, 68, 102);
    private static readonly Color Cyan = Color.FromArgb(0, 229, 255);
    private static readonly Color Text = Color.FromArgb(230, 247, 255);
    private static readonly Color Mute = Color.FromArgb(74, 106, 133);

    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _status;
    private readonly Dictionary<AcousticProfile, ToolStripMenuItem> _profiles = new();
    private readonly ToolStripMenuItem _release;

    public TrayIcon()
    {
        _menu = new ContextMenuStrip
        {
            Renderer = new DarkRenderer(),
            Font = new Font("Microsoft JhengHei UI", 9.5f),
            ShowCheckMargin = true,
            ShowImageMargin = false,
            Padding = new Padding(2, 4, 2, 4),
        };

        var open = new ToolStripMenuItem("開啟 FanCenter") { Font = new Font("Microsoft JhengHei UI", 9.5f, System.Drawing.FontStyle.Bold) };
        open.Click += (_, _) => OpenRequested?.Invoke();
        _status = new ToolStripMenuItem("智慧控溫：未啟用") { Enabled = false };
        _menu.Items.Add(open);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_status);
        foreach (var (profile, name) in new[] { (AcousticProfile.Quiet, "靜音"), (AcousticProfile.Balanced, "平衡"), (AcousticProfile.Performance, "效能") })
        {
            var item = new ToolStripMenuItem($"智慧控溫 · {name}");
            item.Click += (_, _) => ProfileRequested?.Invoke(profile);
            _profiles[profile] = item;
            _menu.Items.Add(item);
        }

        _release = new ToolStripMenuItem("全部交還硬體控制");
        _release.Click += (_, _) => ReleaseAllRequested?.Invoke();
        _menu.Items.Add(_release);
        _menu.Items.Add(new ToolStripSeparator());
        var exit = new ToolStripMenuItem("結束（交還控制並還原設定）");
        exit.Click += (_, _) => ExitRequested?.Invoke();
        _menu.Items.Add(exit);

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "FanCenter 智慧散熱中樞",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                OpenRequested?.Invoke();
            }
        };
    }

    public event Action? OpenRequested;

    public event Action<AcousticProfile>? ProfileRequested;

    public event Action? ReleaseAllRequested;

    public event Action? ExitRequested;

    public void SetTooltip(string text) => _icon.Text = text.Length > 127 ? text[..127] : text;

    public void SetState(bool smartActive, AcousticProfile? profile, bool anyControlled)
    {
        _status.Text = smartActive ? "智慧控溫：運作中" : "智慧控溫：未啟用";
        foreach (var (p, item) in _profiles)
        {
            item.Checked = smartActive && p == profile;
        }

        _release.Enabled = anyControlled;
    }

    public void ShowBalloon(string title, string text) => _icon.ShowBalloonTip(4000, title, text, ToolTipIcon.Info);

    /// <summary>需要使用者處理的警示（標題最多 63 字、內文最多 255 字，超過的部分截掉）。</summary>
    public void ShowAlert(string title, string text, bool critical) =>
        _icon.ShowBalloonTip(10000, Clip(title, 63), Clip(text, 255), critical ? ToolTipIcon.Error : ToolTipIcon.Warning);

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }

    private static Icon LoadIcon()
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/fancenter.ico"));
            if (info is not null)
            {
                using var stream = info.Stream;
                return new Icon(stream, SystemInformation.SmallIconSize);
            }
        }
        catch (Exception)
        {
        }

        return SystemIcons.Application;
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Background;

        public override Color ImageMarginGradientBegin => Background;

        public override Color ImageMarginGradientMiddle => Background;

        public override Color ImageMarginGradientEnd => Background;

        public override Color MenuBorder => Border;

        public override Color MenuItemBorder => Color.FromArgb(0, 150, 170);

        public override Color MenuItemSelected => Selected;

        public override Color MenuItemSelectedGradientBegin => Selected;

        public override Color MenuItemSelectedGradientEnd => Selected;

        public override Color SeparatorDark => Border;

        public override Color SeparatorLight => Background;

        public override Color CheckBackground => Background;

        public override Color CheckSelectedBackground => Selected;

        public override Color CheckPressedBackground => Selected;
    }

    private sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer()
            : base(new DarkColors())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? Mute : e.Item.Selected ? Cyan : Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            var size = Math.Min(r.Width, r.Height) / 2;
            var x = r.Left + ((r.Width - size) / 2);
            var y = r.Top + ((r.Height - size) / 2);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(Cyan);
            e.Graphics.FillEllipse(brush, x, y, size, size);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            var y = e.Item.Height / 2;
            using var pen = new Pen(Border);
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }
    }
}

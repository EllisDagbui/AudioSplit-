using System.Runtime.InteropServices;
using System.Windows;
using AudioSplit.Models;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace AudioSplit.Services;

/// <summary>
/// Manages the Windows notification area (system tray) icon and quick-control menu
/// using Windows Forms NotifyIcon with zero extra NuGet dependencies.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _masterMuteItem;
    private readonly WinForms.ToolStripMenuItem _stopSplitsItem;
    private readonly WinForms.ToolStripMenuItem _defaultOutputMenu;
    private readonly Drawing.Icon _icon;
    private readonly IntPtr _iconHandle;
    private bool _disposed;

    public event Action? ShowRequested;
    public event Action? ToggleMasterMuteRequested;
    public event Action? StopAllSplitsRequested;
    public event Action<string>? SetDefaultOutputRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        (_icon, _iconHandle) = CreateAudioSplitIcon();

        _menu = new WinForms.ContextMenuStrip
        {
            Renderer = new DarkCrimsonMenuRenderer(),
            ShowImageMargin = false
        };

        var showItem = new WinForms.ToolStripMenuItem("Show AudioSplit");
        showItem.Font = new Drawing.Font(showItem.Font, Drawing.FontStyle.Bold);
        showItem.Click += (_, _) => ShowRequested?.Invoke();

        _masterMuteItem = new WinForms.ToolStripMenuItem("Master Mute");
        _masterMuteItem.CheckOnClick = false;
        _masterMuteItem.Click += (_, _) => ToggleMasterMuteRequested?.Invoke();

        _stopSplitsItem = new WinForms.ToolStripMenuItem("Stop Active Splits");
        _stopSplitsItem.Click += (_, _) => StopAllSplitsRequested?.Invoke();

        _defaultOutputMenu = new WinForms.ToolStripMenuItem("Default Output");

        var exitItem = new WinForms.ToolStripMenuItem("Exit AudioSplit");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.Add(showItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_masterMuteItem);
        _menu.Items.Add(_stopSplitsItem);
        _menu.Items.Add(_defaultOutputMenu);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = "AudioSplit — Sound Manager & Splitter",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                ShowRequested?.Invoke();
        };
    }

    public void UpdateState(bool masterMuted, int activeSplitCount, IReadOnlyList<AudioDeviceInfo> outputDevices)
    {
        if (_disposed) return;

        _masterMuteItem.Checked = masterMuted;
        _masterMuteItem.Text = masterMuted ? "Unmute Master" : "Mute Master";
        _stopSplitsItem.Enabled = activeSplitCount > 0;
        _stopSplitsItem.Text = activeSplitCount > 0
            ? $"Stop Active Splits ({activeSplitCount})"
            : "No Active Splits";

        string tooltip = masterMuted
            ? "AudioSplit — Master Muted"
            : activeSplitCount > 0
                ? $"AudioSplit — {activeSplitCount} split{(activeSplitCount == 1 ? "" : "s")} active"
                : "AudioSplit — Sound Manager & Splitter";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;

        _defaultOutputMenu.DropDownItems.Clear();
        foreach (AudioDeviceInfo dev in outputDevices)
        {
            string id = dev.Id;
            var item = new WinForms.ToolStripMenuItem(dev.FriendlyName)
            {
                Checked = dev.IsDefaultConsole
            };
            item.Click += (_, _) => SetDefaultOutputRequested?.Invoke(id);
            _defaultOutputMenu.DropDownItems.Add(item);
        }
        _defaultOutputMenu.Enabled = _defaultOutputMenu.DropDownItems.Count > 0;
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.ShowBalloonTip(2200, title, message, WinForms.ToolTipIcon.Info);
        }
        catch { }
    }

    private static (Drawing.Icon Icon, IntPtr Handle) CreateAudioSplitIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            // Obsidian black rounded badge
            using (var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x0D, 0x0D, 0x11)))
            using (var borderPen = new Drawing.Pen(Drawing.Color.FromArgb(0xEF, 0x44, 0x44), 2.2f))
            {
                g.FillEllipse(bgBrush, 1, 1, 30, 30);
                g.DrawEllipse(borderPen, 1.5f, 1.5f, 29, 29);
            }

            // Crimson equalizer bars
            using var barPen = new Drawing.Pen(Drawing.Color.FromArgb(0xEF, 0x44, 0x44), 3f)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round,
                EndCap = Drawing.Drawing2D.LineCap.Round
            };
            g.DrawLine(barPen, 9, 13, 9, 19);
            g.DrawLine(barPen, 16, 8, 16, 24);
            g.DrawLine(barPen, 23, 12, 23, 20);
        }

        IntPtr hIcon = bmp.GetHicon();
        Drawing.Icon icon = (Drawing.Icon)Drawing.Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        return (icon, IntPtr.Zero);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _notifyIcon.Visible = false; } catch { }
        try { _notifyIcon.Dispose(); } catch { }
        try { _menu.Dispose(); } catch { }
        try { _icon.Dispose(); } catch { }
        if (_iconHandle != IntPtr.Zero)
        {
            try { DestroyIcon(_iconHandle); } catch { }
        }
    }

    private sealed class DarkCrimsonMenuRenderer : WinForms.ToolStripProfessionalRenderer
    {
        public DarkCrimsonMenuRenderer() : base(new DarkCrimsonColorTable()) { }

        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled
                ? Drawing.Color.FromArgb(0xF8, 0xFA, 0xFC)
                : Drawing.Color.FromArgb(0x6E, 0x68, 0x6C);
            base.OnRenderItemText(e);
        }
    }

    private sealed class DarkCrimsonColorTable : WinForms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Bg = Drawing.Color.FromArgb(0x14, 0x14, 0x18);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(0x2A, 0x0E, 0x12);
        private static readonly Drawing.Color Border = Drawing.Color.FromArgb(0x3B, 0x1D, 0x22);
        private static readonly Drawing.Color Accent = Drawing.Color.FromArgb(0xEF, 0x44, 0x44);

        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
        public override Drawing.Color MenuItemBorder => Accent;
        public override Drawing.Color MenuBorder => Border;
        public override Drawing.Color ToolStripDropDownBackground => Bg;
        public override Drawing.Color ImageMarginGradientBegin => Bg;
        public override Drawing.Color ImageMarginGradientMiddle => Bg;
        public override Drawing.Color ImageMarginGradientEnd => Bg;
        public override Drawing.Color SeparatorDark => Border;
        public override Drawing.Color SeparatorLight => Bg;
        public override Drawing.Color CheckBackground => Accent;
        public override Drawing.Color CheckSelectedBackground => Accent;
    }
}

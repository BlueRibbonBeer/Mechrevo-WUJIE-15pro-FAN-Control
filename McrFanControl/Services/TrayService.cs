using System.Drawing;
using System.Drawing.Drawing2D;
using WinForms = System.Windows.Forms;

namespace McrFanControl.Services;

public class TrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly Icon _icon;
    private bool _disposed;

    public event Action? ShowRequested;
    public event Action? AutoEcRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        _icon = LoadAppIcon();
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowRequested?.Invoke());
        menu.Items.Add("恢复 EC 自动", null, (_, _) => AutoEcRequested?.Invoke());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = "MCR Fan Control",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }

    public void UpdateTooltip(string text)
    {
        if (_disposed) return;
        // NotifyIcon.Text limit is 63 chars on Windows
        _notifyIcon.Text = text.Length > 63 ? text[..63] : text;
    }

    public void ShowMinimizedBalloon()
    {
        if (_disposed) return;
        _notifyIcon.ShowBalloonTip(1500, "MCR Fan Control", "已最小化到系统托盘，双击图标可恢复窗口。", WinForms.ToolTipIcon.Info);
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico"));
            if (streamInfo?.Stream != null)
            {
                using var stream = streamInfo.Stream;
                return new Icon(stream);
            }
        }
        catch { }

        return CreateFanIcon();
    }

    private static Icon CreateFanIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(255, 13, 148, 136));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var bladeBrush = new SolidBrush(Color.White);
            for (int i = 0; i < 3; i++)
            {
                var state = g.Save();
                g.TranslateTransform(16, 16);
                g.RotateTransform(i * 120);
                g.FillEllipse(bladeBrush, -3, -11, 6, 10);
                g.Restore(state);
            }

            using var hubBrush = new SolidBrush(Color.FromArgb(255, 24, 24, 27));
            g.FillEllipse(hubBrush, 12, 12, 8, 8);
        }

        var hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _icon.Dispose();
    }
}

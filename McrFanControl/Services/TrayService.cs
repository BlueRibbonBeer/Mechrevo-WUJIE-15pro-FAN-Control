using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using WinForms = System.Windows.Forms;

namespace McrFanControl.Services;

public class TrayService : IDisposable
{
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private const int FrameCount = 12;          // frames per full revolution
    private const int MinIntervalMs = 40;       // fastest spin (~125 RPM visual)
    private const int MaxIntervalMs = 400;      // slowest spin before stopping
    private const int IconSize = 16;

    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly Icon _staticIcon;
    private readonly Icon[] _frames;
    private readonly WinForms.Timer _animTimer;
    private int _frameIndex;
    private bool _animating;
    private bool _disposed;

    public event Action? ShowRequested;
    public event Action? AutoEcRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        _staticIcon = LoadAppIcon();
        _frames = BuildSpinFrames();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowRequested?.Invoke());
        menu.Items.Add("恢复 EC 自动", null, (_, _) => AutoEcRequested?.Invoke());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _staticIcon,
            Text = "MCR Fan Control",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke();

        _animTimer = new WinForms.Timer();
        _animTimer.Tick += (_, _) =>
        {
            if (_disposed) return;
            _frameIndex = (_frameIndex + 1) % FrameCount;
            _notifyIcon.Icon = _frames[_frameIndex];
        };
    }

    /// <summary>
    /// Sets the animation speed from the real fan speed. <paramref name="fanRpm"/> &lt;= 0 stops
    /// the spin (static icon); otherwise the icon turns faster the faster the fans blow.
    /// Must be called on the UI thread.
    /// </summary>
    public void SetSpinSpeed(int fanRpm)
    {
        if (_disposed) return;

        if (fanRpm <= 0)
        {
            StopSpin();
            return;
        }

        // ~1000 RPM -> slowest visible spin, ~5000 RPM -> fastest
        double t = Math.Clamp((fanRpm - 800.0) / (5000.0 - 800.0), 0.0, 1.0);
        int interval = (int)Math.Round(MaxIntervalMs + (MinIntervalMs - MaxIntervalMs) * t);

        _animTimer.Interval = interval;
        if (!_animating)
        {
            _animating = true;
            _animTimer.Start();
        }
    }

    private void StopSpin()
    {
        if (!_animating) return;
        _animTimer.Stop();
        _animating = false;
        _frameIndex = 0;
        _notifyIcon.Icon = _staticIcon;
    }

    public void EnsureVisible()
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Visible = true;
        }
        catch { }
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

    // ---------- icon generation ----------

    private static Icon[] BuildSpinFrames()
    {
        var frames = new Icon[FrameCount];
        for (int i = 0; i < FrameCount; i++)
            frames[i] = CreateFanIcon(i * 360.0 / FrameCount, IconSize);
        return frames;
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
                // Pick the small (16x16) variant so the tray icon stays crisp on HiDPI.
                using var big = new Icon(stream);
                return new Icon(big, WinForms.SystemInformation.SmallIconSize);
            }
        }
        catch { }

        return CreateFanIcon(0, WinForms.SystemInformation.SmallIconSize.Width);
    }

    private static Icon CreateFanIcon(double angleDeg, int size)
    {
        using var bmp = new Bitmap(size, size);
        float s = size / 32f;
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.ScaleTransform(s, s);

            using var bgBrush = new SolidBrush(Color.FromArgb(255, 13, 148, 136));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var bladeBrush = new SolidBrush(Color.White);
            for (int i = 0; i < 3; i++)
            {
                var state = g.Save();
                g.TranslateTransform(16, 16);
                g.RotateTransform((float)angleDeg + i * 120);
                // Asymmetric blade so rotation is actually visible
                var pts = new[]
                {
                    new PointF(-2.5f, -3f),
                    new PointF(-4f, -13f),
                    new PointF(2f, -11f),
                    new PointF(3f, -4f)
                };
                g.FillPolygon(bladeBrush, pts);
                g.Restore(state);
            }

            using var hubBrush = new SolidBrush(Color.FromArgb(255, 24, 24, 27));
            g.FillEllipse(hubBrush, 12.5f, 12.5f, 7, 7);
        }

        IntPtr h = bmp.GetHicon();
        try
        {
            // Clone so the icon owns its handle; the temporary HICON is released right away.
            using var tmp = Icon.FromHandle(h);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(h);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _animTimer.Stop();
        _animTimer.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _staticIcon.Dispose();
        foreach (var f in _frames)
            f.Dispose();
    }
}

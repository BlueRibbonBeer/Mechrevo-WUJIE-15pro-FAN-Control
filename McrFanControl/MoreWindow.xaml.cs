using System.ComponentModel;
using System.Windows;

namespace McrFanControl;

/// <summary>
/// Centered "More" dialog (auto-start + diagnostic log). Owned by the main window;
/// closing only hides it so the log survives across open/close cycles.
/// </summary>
public partial class MoreWindow : Window
{
    public const int MaxLogLines = 500;

    private bool _suppressAutoStartEvent;

    public event Action? ProbeRequested;
    public event Action<bool>? AutoStartChanged;
    public event Action? Hidden;

    public MoreWindow()
    {
        InitializeComponent();
        UpdateLogCount();
    }

    /// <summary>
    /// Shows the dialog centered on the main window. The Owner can only be assigned once the
    /// owner window has been shown, so it is set here rather than in the constructor.
    /// </summary>
    public void ShowCentered(Window owner)
    {
        try
        {
            if (Owner != owner)
                Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        catch
        {
            // Owner switch not allowed (window already shown once) - center on screen instead
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        Show();
        Activate();
    }

    /// <summary>Appends a log line, keeping at most <see cref="MaxLogLines"/> lines in the box.</summary>
    public void AppendLog(string message)
    {
        TxtLog.AppendText(message + Environment.NewLine);

        // Hard cap: each append adds exactly one line, so when we are one over the cap
        // drop only the oldest line (cheap single substring, no full re-split).
        if (TxtLog.LineCount > MaxLogLines)
        {
            string text = TxtLog.Text;
            int nl = text.IndexOf('\n');
            if (nl >= 0)
                TxtLog.Text = text[(nl + 1)..];
        }

        TxtLog.ScrollToEnd();
        UpdateLogCount();
    }

    public void ClearLog()
    {
        TxtLog.Clear();
        UpdateLogCount();
    }

    public void SetAutoStartChecked(bool value)
    {
        _suppressAutoStartEvent = true;
        ChkAutoStart.IsChecked = value;
        _suppressAutoStartEvent = false;
    }

    private void UpdateLogCount()
    {
        int lines = Math.Max(0, TxtLog.LineCount - 1);
        TxtLogCount.Text = $"{lines} / {MaxLogLines}";
    }

    private void BtnProbe_Click(object sender, RoutedEventArgs e) => ProbeRequested?.Invoke();

    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => ClearLog();

    private void ChkAutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoStartEvent) return;
        AutoStartChanged?.Invoke(ChkAutoStart.IsChecked == true);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        base.OnKeyDown(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Hide instead of destroy; main window keeps a single instance.
        e.Cancel = true;
        Hide();
        Hidden?.Invoke();
    }
}

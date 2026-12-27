using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Runtime.InteropServices;

namespace InterviewPilot;

public partial class TeleprompterWindow : Window
{
    public event Action? StartRequested;
    public event Action? StopRequested;
    private const uint WdaExcludeFromCapture = 0x11;
    private const int GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000L;
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    private bool _listening;
    private bool _allowClose;

    public TeleprompterWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            ApplyRoundedCorners();
            ApplyCaptureProtection();
            ApplyNoActivate();
        };
    }

    private void ApplyRoundedCorners()
    {
        // Windows 11 rounds the window corners; older Windows ignores this silently.
        try
        {
            var preference = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref preference, sizeof(int));
        }
        catch
        {
        }
    }

    private void ApplyNoActivate()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GwlExStyle).ToInt64() : GetWindowLong32(hwnd, GwlExStyle);
        if (IntPtr.Size == 8)
            SetWindowLongPtr64(hwnd, GwlExStyle, new IntPtr(style | WsExNoActivate));
        else
            SetWindowLong32(hwnd, GwlExStyle, (int)(style | WsExNoActivate));

        HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr handle, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg != WmMouseActivate) return IntPtr.Zero;
            handled = true;
            return new IntPtr(MaNoActivate);
        });
    }

    private void ApplyCaptureProtection()
    {
        string? problem = null;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            problem = "Capture exclusion requires Windows 10 version 2004 or later.";
        else if (!SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, WdaExcludeFromCapture))
            problem = $"Windows could not enable capture exclusion (error {Marshal.GetLastWin32Error()}).";

        if (problem is not null)
            Dispatcher.BeginInvoke(() => MessageBox.Show(this, problem + " The teleprompter may appear in recordings.",
                "Capture protection unavailable", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    public void SetListening(bool listening, bool busy = false)
    {
        _listening = listening;
        ListenButton.Content = listening ? "Stop" : "Start";
        ListenButton.IsEnabled = !busy;
        if (!busy)
        {
            StateText.Text = listening ? "Listening" : "Stopped";
            StateDot.Fill = Brush(listening ? "Success" : "TextMuted");
        }
    }

    public void SetStatus(string status)
    {
        StateText.Text = status;
        var key = status.Contains("Error", StringComparison.OrdinalIgnoreCase) ? "Danger"
            : status.Contains("Prepar", StringComparison.OrdinalIgnoreCase) || status.Contains("Thinking", StringComparison.OrdinalIgnoreCase) ? "Warning"
            : status.Contains("Speaking", StringComparison.OrdinalIgnoreCase) || status.Contains("Starting", StringComparison.OrdinalIgnoreCase) ? "Accent"
            : _listening ? "Success" : "TextMuted";
        StateDot.Fill = Brush(key);
    }

    private System.Windows.Media.Brush Brush(string key) =>
        (System.Windows.Media.Brush)FindResource(key);

    public void BeginAnswer(string question)
    {
        QuestionText.Text = question;
        AnswerText.Text = "Thinking…";
        AnswerText.FontSize = 18;
        AnswerText.LineHeight = 25;
        AnswerScroll.ScrollToHome();
    }

    public void SetAnswer(string answer)
    {
        AnswerText.Text = answer;
    }

    public void ShowError(string message)
    {
        StateText.Text = "Error";
        if (string.IsNullOrWhiteSpace(AnswerText.Text) || AnswerText.Text == "Thinking…")
            AnswerText.Text = message;
        else
            AnswerText.Text += "\n\n[Answer interrupted: " + message + "]";
    }

    public void CloseForShutdown()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        Hide();
        e.Handled = true;
    }

    private void Hide_Click(object sender, RoutedEventArgs e) => Hide();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var text = AnswerText.Text;
        if (string.IsNullOrWhiteSpace(text) || text == "Thinking…") return;
        try { Clipboard.SetText(text); } catch { }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        QuestionText.Text = string.Empty;
        AnswerText.Text = "Your answer will appear here when you start listening.";
        AnswerText.FontSize = 18;
        AnswerText.LineHeight = 25;
        AnswerScroll.ScrollToHome();
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsLoaded) Opacity = e.NewValue;
    }

    private void Listen_Click(object sender, RoutedEventArgs e)
    {
        if (_listening) StopRequested?.Invoke();
        else StartRequested?.Invoke();
    }

    private void Smaller_Click(object sender, RoutedEventArgs e) => SetFontSize(AnswerText.FontSize - 2);
    private void Larger_Click(object sender, RoutedEventArgs e) => SetFontSize(AnswerText.FontSize + 2);
    private void SetFontSize(double value)
    {
        AnswerText.FontSize = Math.Clamp(value, 14, 48);
        AnswerText.LineHeight = AnswerText.FontSize * 1.4;
    }
    private void OnTop_Changed(object sender, RoutedEventArgs e) => Topmost = (sender as System.Windows.Controls.CheckBox)?.IsChecked == true;
}

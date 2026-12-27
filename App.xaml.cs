using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;

namespace InterviewPilot;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private readonly ManualResetEvent _stopping = new(false);
    private bool _ownsMutex;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    protected override void OnStartup(StartupEventArgs e)
    {
        // A per-user, per-session name also makes different installed/portable copies
        // cooperate without blocking a different Windows account or desktop session.
        var user = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var name = $"Local\\InterviewPilot.{user}";
        _instanceMutex = new Mutex(true, name + ".Instance", out var created);
        if (!created)
        {
            // The first instance creates the event immediately after the mutex. Allow a
            // brief startup race for it to appear before reporting a failed activation.
            var notified = false;
            for (var i = 0; i < 30 && !notified; i++)
            {
                try
                {
                    using var signal = EventWaitHandle.OpenExisting(name + ".Activate");
                    AllowSetForegroundWindow(-1);
                    signal.Set();
                    notified = true;
                }
                catch (WaitHandleCannotBeOpenedException) { Thread.Sleep(100); }
            }
            if (!notified)
                MessageBox.Show("InterviewPilot is already running but could not be activated. Use the InterviewPilot system tray icon to open it.",
                    "InterviewPilot", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _ownsMutex = true;
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Activate");
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        base.OnStartup(e);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        _ = Task.Run(WaitForActivation);
    }

    private void WaitForActivation()
    {
        var handles = new WaitHandle[] { _activateEvent!, _stopping };
        while (WaitHandle.WaitAny(handles) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (MainWindow is MainWindow window) window.RestoreMainWindow();
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _stopping.Set();
        // The background waiter can still be returning; OS handles are released on exit.
        if (_ownsMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"InterviewPilot hit an unexpected error:\n\n{e.Exception.Message}\n\nThe session will keep running if possible.",
            "InterviewPilot error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}

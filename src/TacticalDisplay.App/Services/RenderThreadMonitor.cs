using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;

namespace TacticalDisplay.App.Services;

/// <summary>
/// Finds out when the render thread of WPF has died, for example because the display was turned off. The program itself runs on
/// then, and an old picture stays on the screen that looks like a live one. WPF tells about it only when a window changes, and it
/// cannot start the thread again, so the error has to end the program and the watchdog starts it anew.
/// </summary>
internal sealed class RenderThreadMonitor : IDisposable
{
    private const int DisplayChangeMessage = 0x007E;
    private const int PowerBroadcastMessage = 0x0218;
    private const int PowerSettingChange = 0x8013;
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private static readonly TimeSpan RegularInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DisplaySettlingTime = TimeSpan.FromSeconds(1);

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = RegularInterval };
    private readonly HwndSource _source;
    private readonly IntPtr _notification;

    public RenderThreadMonitor(Window window)
    {
        _source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)!;
        _source.AddHook(OnMessage);
        var setting = ConsoleDisplayState;
        _notification = RegisterPowerSettingNotification(_source.Handle, ref setting, 0);
        _timer.Tick += (_, _) =>
        {
            _timer.Interval = RegularInterval;
            CheckRenderThread();
        };
        _timer.Start();
    }

    /// <summary>
    /// Opening a tiny window off the screen makes WPF wait for its render thread. If that is dead, WPF throws
    /// UCEERR_RENDERTHREADFAILURE, which goes to the handler of unhandled errors in App.
    /// </summary>
    private static void CheckRenderThread()
    {
        var probe = new Window
        {
            Width = 1,
            Height = 1,
            Left = -30000,
            Top = -30000,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        probe.Show();
        probe.Close();
    }

    private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // The display turned on or off, or its settings changed: check soon instead of at the next regular time.
        if (message == DisplayChangeMessage || message == PowerBroadcastMessage && wParam == PowerSettingChange)
        {
            _timer.Stop();
            _timer.Interval = DisplaySettlingTime;
            _timer.Start();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        _timer.Stop();
        _source.RemoveHook(OnMessage);
        if (_notification != IntPtr.Zero) UnregisterPowerSettingNotification(_notification);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid powerSetting, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr notification);
}

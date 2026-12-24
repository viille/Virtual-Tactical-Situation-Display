using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TacticalDisplay.App.Services;

/// <summary>
/// Keeps the picture alive when Windows turns the display off. That can kill the render thread of WPF while it draws with the
/// graphics card. The program itself runs on then, and an old picture stays on the screen that looks like a live one. Drawing
/// without the graphics card while the display is off avoids it.
/// If the thread dies anyway, WPF tells about it only when a window changes, and it cannot start the thread again. The regular
/// check brings the error out, which ends the program, and the watchdog starts it anew.
/// </summary>
internal sealed class RenderThreadMonitor : IDisposable
{
    private const int DisplayChangeMessage = 0x007E;
    private const int PowerBroadcastMessage = 0x0218;
    private const int PowerSettingChange = 0x8013;
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private static readonly TimeSpan RegularInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DisplaySettlingTime = TimeSpan.FromSeconds(3);

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = RegularInterval };
    private readonly HwndSource _source;
    private readonly IntPtr _notification;
    private readonly Action<bool> _displayChanged;
    private bool _displayOn = true;

    /// <param name="window">A window that is open.</param>
    /// <param name="displayChanged">Gets false when the display turns off, and true when it is on and drawing is normal again.</param>
    public RenderThreadMonitor(Window window, Action<bool> displayChanged)
    {
        _displayChanged = displayChanged;
        _source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)!;
        _source.AddHook(OnMessage);
        var setting = ConsoleDisplayState;
        _notification = RegisterPowerSettingNotification(_source.Handle, ref setting, 0);
        _timer.Tick += (_, _) =>
        {
            _timer.Interval = RegularInterval;
            if (_displayOn && RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly)
            {
                RenderOptions.ProcessRenderMode = RenderMode.Default;
                _displayChanged(true);
            }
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
        var powerSettingChanged = message == PowerBroadcastMessage && wParam == PowerSettingChange;
        if (powerSettingChanged && Marshal.PtrToStructure<Guid>(lParam) == ConsoleDisplayState)
        {
            // The value follows the setting and the length of the value: 0 is off, 1 is on, and 2 is dimmed.
            _displayOn = Marshal.ReadInt32(lParam, 20) != 0;
            if (!_displayOn)
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                _displayChanged(false);
            }
        }

        // The display turned on or off, or its settings changed: check soon instead of at the next regular time.
        if (message == DisplayChangeMessage || powerSettingChanged)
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

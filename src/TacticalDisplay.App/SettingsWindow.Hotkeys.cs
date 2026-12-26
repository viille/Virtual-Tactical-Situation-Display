using System.Windows;
using System.Windows.Input;
using TacticalDisplay.App.ViewModels;

namespace TacticalDisplay.App;

/// <summary>Reads the key or button that the user presses for a hotkey.</summary>
public partial class SettingsWindow
{
    private HotkeyBindingViewModel? _capturedRow;
    private bool _capturesKeyboard;

    private void StartHotkeys()
    {
        _hotkeyService.GamepadButtonPressed += OnGamepadButtonPressed;
        _hotkeyService.JoystickButtonPressed += OnJoystickButtonPressed;
        Deactivated += OnCaptureLost;
        Tabs.SelectionChanged += OnCaptureLost;
        Closed += (_, _) =>
        {
            StopCapture();
            _hotkeyService.GamepadButtonPressed -= OnGamepadButtonPressed;
            _hotkeyService.JoystickButtonPressed -= OnJoystickButtonPressed;
        };
    }

    public void ShowHotkeys() => Tabs.SelectedItem = HotkeysTab;

    private void OnAckNotNeededClick(object sender, RoutedEventArgs e) => _viewModel.AckHotkeyReminder = false;
    private void OnSetKeyboardHotkeyClick(object sender, RoutedEventArgs e) => StartCapture(sender, keyboard: true);
    private void OnSetGamepadHotkeyClick(object sender, RoutedEventArgs e) => StartCapture(sender, keyboard: false);
    private void OnCaptureLost(object? sender, EventArgs e) => StopCapture();

    private void StartCapture(object sender, bool keyboard)
    {
        StopCapture();
        if (sender is not FrameworkElement { DataContext: HotkeyBindingViewModel row }) return;
        (_capturedRow, _capturesKeyboard) = (row, keyboard);
        _hotkeyService.SuppressActions = true;
        if (keyboard) row.IsKeyboardCaptureActive = true;
        else row.IsGamepadCaptureActive = true;
    }

    private void StopCapture()
    {
        if (_capturedRow is not { } row) return;
        row.IsKeyboardCaptureActive = false;
        row.IsGamepadCaptureActive = false;
        _capturedRow = null;
        _hotkeyService.SuppressActions = false;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_capturedRow is not { } row) return;
        e.Handled = true;
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key
        };
        if (key is Key.Delete or Key.Back)
        {
            if (_capturesKeyboard) row.SetKeyboard(string.Empty);
            else row.SetGamepad(string.Empty);
            StopCapture();
        }
        else if (key == Key.Escape)
        {
            StopCapture();
        }
        else if (_capturesKeyboard && key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin))
        {
            row.SetKeyboard(FormatKeyboardBinding(key, Keyboard.Modifiers));
            StopCapture();
        }
    }

    private void OnGamepadButtonPressed(object? sender, Services.GamepadButtonPressedEventArgs e) => CaptureButton(e.Button);
    private void OnJoystickButtonPressed(object? sender, Services.JoystickButtonPressedEventArgs e) => CaptureButton(e.BindingText);

    private void CaptureButton(string button)
    {
        if (_capturedRow is not { } row || _capturesKeyboard) return;
        row.SetGamepad(button);
        StopCapture();
    }

    private static string FormatKeyboardBinding(Key key, ModifierKeys modifiers)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key switch
        {
            Key.Prior => "PageUp",
            Key.Next => "PageDown",
            Key.Return => "Enter",
            _ => key.ToString()
        });
        return string.Join("+", parts);
    }
}

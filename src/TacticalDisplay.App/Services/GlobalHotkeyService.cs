using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Services;

public sealed class GlobalHotkeyService : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int XInputMaxControllers = 4;
    private const int MaxJoystickDevices = 16;
    private const uint JoyReturnButtons = 0x00000080;
    private const uint JoyNoError = 0;

    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _executeAction;
    private readonly LowLevelKeyboardProc _keyboardProc;
    private readonly DispatcherTimer _gamepadTimer;
    // Windows silently removes a hook whose thread answers too slowly, and reports nothing. The hook therefore has
    // a thread of its own that a busy user interface cannot delay, and it is installed again at intervals.
    private static readonly TimeSpan HookRenewalInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EmptySlotPollInterval = TimeSpan.FromSeconds(2);
    // Used only on the hook thread.
    private readonly Dictionary<string, uint> _pressedKeyboardBindings = new(StringComparer.OrdinalIgnoreCase);
    private long _emptySlotsPolledAt;
    private readonly XInputState[] _previousGamepadStates = new XInputState[XInputMaxControllers];
    private readonly bool[] _previousGamepadConnected = new bool[XInputMaxControllers];
    private readonly uint[] _previousJoystickButtons = new uint[MaxJoystickDevices];
    private readonly bool[] _previousJoystickConnected = new bool[MaxJoystickDevices];
    private volatile Dictionary<string, string> _keyboardBindings = new(StringComparer.OrdinalIgnoreCase);
    private List<GamepadBinding> _gamepadBindings = [];
    private List<JoystickBinding> _joystickBindings = [];
    private Thread? _hookThread;
    private Dispatcher? _hookDispatcher;
    private IntPtr _keyboardHook;
    private volatile bool _suppressActions;
    private bool _disposed;

    public GlobalHotkeyService(Dispatcher dispatcher, Action<string> executeAction)
    {
        _dispatcher = dispatcher;
        _executeAction = executeAction;
        _keyboardProc = KeyboardHookCallback;
        _gamepadTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _gamepadTimer.Tick += (_, _) => PollGamepads();
    }

    public event EventHandler<GamepadButtonPressedEventArgs>? GamepadButtonPressed;
    public event EventHandler<JoystickButtonPressedEventArgs>? JoystickButtonPressed;

    public bool SuppressActions { get => _suppressActions; set => _suppressActions = value; }

    public void Start(IEnumerable<HotkeyBinding> bindings)
    {
        UpdateBindings(bindings);
        if (_hookThread is null)
        {
            using var ready = new ManualResetEventSlim();
            _hookThread = new Thread(() => RunHookThread(ready)) { IsBackground = true, Name = "VTSD keyboard hook" };
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();
            ready.Wait();
        }

        if (!_gamepadTimer.IsEnabled)
        {
            _gamepadTimer.Start();
        }
    }

    public void UpdateBindings(IEnumerable<HotkeyBinding> bindings)
    {
        var keyboardBindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gamepadBindings = new List<GamepadBinding>();
        var joystickBindings = new List<JoystickBinding>();

        foreach (var binding in bindings.Where(static binding => binding.IsEnabled))
        {
            if (TryNormalizeKeyboardBinding(binding.Keyboard, out var keyboard))
            {
                keyboardBindings[keyboard] = binding.Action;
            }

            if (TryParseGamepadBinding(binding.Gamepad, binding.Action, out var gamepad))
            {
                gamepadBindings.Add(gamepad);
            }

            if (TryParseJoystickBinding(binding.Gamepad, binding.Action, out var joystick))
            {
                joystickBindings.Add(joystick);
            }
        }

        _keyboardBindings = keyboardBindings;
        _gamepadBindings = gamepadBindings;
        _joystickBindings = joystickBindings;
        _hookDispatcher?.BeginInvoke(_pressedKeyboardBindings.Clear);
    }

    private void RunHookThread(ManualResetEventSlim ready)
    {
        _hookDispatcher = Dispatcher.CurrentDispatcher;
        ready.Set();
        RenewKeyboardHook();
        var timer = new DispatcherTimer(HookRenewalInterval, DispatcherPriority.Normal, (_, _) => RenewKeyboardHook(), _hookDispatcher);
        Dispatcher.Run();
        timer.Stop();
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        _keyboardHook = IntPtr.Zero;
    }

    private void RenewKeyboardHook()
    {
        var renewed = SetKeyboardHook(_keyboardProc);
        if (renewed == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            DataSourceDebugLog.ThrottledDebug("Input", "keyboard-hook-failed", TimeSpan.FromMinutes(5), () => $"Global keyboard hook failed | win32={error}");
            return;
        }

        var previous = _keyboardHook;
        _keyboardHook = renewed;
        if (previous != IntPtr.Zero) UnhookWindowsHookEx(previous);
        // A key release that was missed would otherwise block its hotkey for good.
        foreach (var released in _pressedKeyboardBindings.Where(pressed => !IsVirtualKeyDown((int)pressed.Value)).Select(pressed => pressed.Key).ToList())
            _pressedKeyboardBindings.Remove(released);
    }

    private IntPtr KeyboardHookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && (wParam == WmKeyDown || wParam == WmSysKeyDown || wParam == WmKeyUp || wParam == WmSysKeyUp))
        {
            var hook = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            if (TryBuildKeyboardBinding(hook.VkCode, out var binding))
            {
                if (wParam == WmKeyUp || wParam == WmSysKeyUp)
                {
                    ReleasePressedKeyboardBinding(hook.VkCode);
                }
                else if (_keyboardBindings.TryGetValue(binding, out var action) &&
                         _pressedKeyboardBindings.TryAdd(binding, hook.VkCode))
                {
                    Dispatch(action);
                }
            }
        }

        return CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    private void ReleasePressedKeyboardBinding(uint virtualKey)
    {
        foreach (var pressed in _pressedKeyboardBindings.Where(pressed => pressed.Value == virtualKey).Select(pressed => pressed.Key).ToList())
            _pressedKeyboardBindings.Remove(pressed);
    }

    private bool TryBuildKeyboardBinding(uint virtualKey, out string binding)
    {
        binding = string.Empty;
        var key = KeyInterop.KeyFromVirtualKey((int)virtualKey);
        if (key == Key.None ||
            key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return false;
        }

        var parts = new List<string>();
        if (IsVirtualKeyDown(0x11))
        {
            parts.Add("Ctrl");
        }

        if (IsVirtualKeyDown(0x12))
        {
            parts.Add("Alt");
        }

        if (IsVirtualKeyDown(0x10))
        {
            parts.Add("Shift");
        }

        if (IsVirtualKeyDown(0x5B) || IsVirtualKeyDown(0x5C))
        {
            parts.Add("Win");
        }

        parts.Add(NormalizeKeyName(key));
        binding = string.Join("+", parts);
        return true;
    }

    private static bool TryNormalizeKeyboardBinding(string? value, out string binding)
    {
        binding = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var modifiers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        string? keyName = null;
        foreach (var rawPart in value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var part = rawPart.Equals("Control", StringComparison.OrdinalIgnoreCase) ? "Ctrl" : rawPart;
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Shift", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Win", StringComparison.OrdinalIgnoreCase))
            {
                modifiers.Add(CanonicalModifier(part));
                continue;
            }

            if (!Enum.TryParse<Key>(part, ignoreCase: true, out var key) || key == Key.None)
            {
                return false;
            }

            keyName = NormalizeKeyName(key);
        }

        if (string.IsNullOrWhiteSpace(keyName))
        {
            return false;
        }

        var ordered = new[] { "Ctrl", "Alt", "Shift", "Win" }.Where(modifiers.Contains).Append(keyName);
        binding = string.Join("+", ordered);
        return true;
    }

    private static string CanonicalModifier(string modifier) =>
        modifier.Equals("Control", StringComparison.OrdinalIgnoreCase) || modifier.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ? "Ctrl" :
        modifier.Equals("Alt", StringComparison.OrdinalIgnoreCase) ? "Alt" :
        modifier.Equals("Shift", StringComparison.OrdinalIgnoreCase) ? "Shift" :
        "Win";

    private static string NormalizeKeyName(Key key) =>
        key switch
        {
            Key.Prior => "PageUp",
            Key.Next => "PageDown",
            Key.Return => "Enter",
            Key.Escape => "Esc",
            _ => key.ToString()
        };

    private void PollGamepads()
    {
        // Asking about a slot without a device is slow in Windows, so those slots are asked less often.
        var pollEmptySlots = _emptySlotsPolledAt == 0 || Stopwatch.GetElapsedTime(_emptySlotsPolledAt) >= EmptySlotPollInterval;
        if (pollEmptySlots) _emptySlotsPolledAt = Stopwatch.GetTimestamp();
        for (var index = 0; index < XInputMaxControllers; index++)
        {
            if (!_previousGamepadConnected[index] && !pollEmptySlots) continue;
            if (XInputGetState(index, out var state) != 0)
            {
                _previousGamepadConnected[index] = false;
                _previousGamepadStates[index] = default;
                continue;
            }

            var previousButtons = _previousGamepadConnected[index]
                ? _previousGamepadStates[index].Gamepad.Buttons
                : state.Gamepad.Buttons;
            var currentButtons = state.Gamepad.Buttons;
            var pressedButtons = (ushort)(currentButtons & ~previousButtons);
            if (pressedButtons != 0)
            {
                foreach (var button in GamepadButtons)
                {
                    if ((pressedButtons & button.Value) != 0)
                    {
                        GamepadButtonPressed?.Invoke(this, new GamepadButtonPressedEventArgs(index, button.Key));
                    }
                }

                if (SuppressActions)
                {
                    _previousGamepadConnected[index] = true;
                    _previousGamepadStates[index] = state;
                    continue;
                }

                foreach (var binding in _gamepadBindings)
                {
                    if ((binding.ControllerIndex is null || binding.ControllerIndex.Value == index) &&
                        (pressedButtons & binding.Button) != 0)
                    {
                        Dispatch(binding.Action);
                    }
                }
            }

            _previousGamepadConnected[index] = true;
            _previousGamepadStates[index] = state;
        }

        PollJoysticks(pollEmptySlots);
    }

    private void PollJoysticks(bool pollEmptySlots)
    {
        var deviceCount = (int)Math.Min(joyGetNumDevs(), (uint)MaxJoystickDevices);
        for (var index = 0; index < MaxJoystickDevices; index++)
        {
            if (!_previousJoystickConnected[index] && !pollEmptySlots) continue;
            if (index >= deviceCount)
            {
                _previousJoystickConnected[index] = false;
                _previousJoystickButtons[index] = 0;
                continue;
            }

            var info = new JoystickInfoEx { Size = (uint)Marshal.SizeOf<JoystickInfoEx>(), Flags = JoyReturnButtons };
            if (joyGetPosEx((uint)index, ref info) != JoyNoError)
            {
                _previousJoystickConnected[index] = false;
                _previousJoystickButtons[index] = 0;
                continue;
            }

            var previousButtons = _previousJoystickConnected[index] ? _previousJoystickButtons[index] : info.Buttons;
            var pressedButtons = info.Buttons & ~previousButtons;
            if (pressedButtons != 0)
            {
                for (var button = 0; button < 32; button++)
                {
                    var mask = 1u << button;
                    if ((pressedButtons & mask) == 0)
                    {
                        continue;
                    }

                    var buttonNumber = button + 1;
                    var bindingText = $"Joystick{index + 1}:Button{buttonNumber}";
                    JoystickButtonPressed?.Invoke(this, new JoystickButtonPressedEventArgs(
                        index,
                        buttonNumber,
                        bindingText));

                    foreach (var binding in _joystickBindings)
                    {
                        if (binding.DeviceIndex == index && binding.ButtonNumber == buttonNumber)
                        {
                            Dispatch(binding.Action);
                        }
                    }
                }
            }

            _previousJoystickConnected[index] = true;
            _previousJoystickButtons[index] = info.Buttons;
        }
    }

    private static bool TryParseGamepadBinding(string? value, string action, out GamepadBinding binding)
    {
        binding = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        int? controllerIndex = null;
        var buttonText = value.Trim();
        var parts = buttonText.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2)
        {
            buttonText = parts[1];
            var controller = parts[0].StartsWith("Gamepad", StringComparison.OrdinalIgnoreCase)
                ? parts[0]["Gamepad".Length..]
                : parts[0];
            if (!int.TryParse(controller, out var oneBasedIndex) || oneBasedIndex < 1 || oneBasedIndex > XInputMaxControllers)
            {
                return false;
            }

            controllerIndex = oneBasedIndex - 1;
        }

        if (!GamepadButtons.TryGetValue(buttonText, out var button))
        {
            return false;
        }

        binding = new GamepadBinding(action, controllerIndex, button);
        return true;
    }

    private static bool TryParseJoystickBinding(string? value, string action, out JoystickBinding binding)
    {
        binding = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Trim().Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 ||
            !parts[0].StartsWith("Joystick", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(parts[0]["Joystick".Length..], out var oneBasedDevice) ||
            oneBasedDevice < 1 || oneBasedDevice > MaxJoystickDevices ||
            !parts[1].StartsWith("Button", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(parts[1]["Button".Length..], out var buttonNumber) ||
            buttonNumber < 1 || buttonNumber > 32)
        {
            return false;
        }

        binding = new JoystickBinding(action, oneBasedDevice - 1, buttonNumber);
        return true;
    }

    private void Dispatch(string action)
    {
        if (SuppressActions)
        {
            return;
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        _dispatcher.BeginInvoke(() => _executeAction(action), DispatcherPriority.Send);
    }

    private static bool IsVirtualKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private static IntPtr SetKeyboardHook(LowLevelKeyboardProc proc)
    {
        using var process = Process.GetCurrentProcess();
        return SetWindowsHookEx(WhKeyboardLl, proc, GetModuleHandle(process.MainModule?.ModuleName), 0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gamepadTimer.Stop();
        _hookDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
        _hookThread?.Join(TimeSpan.FromSeconds(1));
    }

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);

    private readonly record struct GamepadBinding(string Action, int? ControllerIndex, ushort Button);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    private static readonly IReadOnlyDictionary<string, ushort> GamepadButtons =
        new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["DPadUp"] = 0x0001,
            ["DPadDown"] = 0x0002,
            ["DPadLeft"] = 0x0004,
            ["DPadRight"] = 0x0008,
            ["Start"] = 0x0010,
            ["Back"] = 0x0020,
            ["LeftThumb"] = 0x0040,
            ["RightThumb"] = 0x0080,
            ["LeftShoulder"] = 0x0100,
            ["RightShoulder"] = 0x0200,
            ["A"] = 0x1000,
            ["B"] = 0x2000,
            ["X"] = 0x4000,
            ["Y"] = 0x8000
        };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(int dwUserIndex, out XInputState pState);

    [DllImport("winmm.dll")]
    private static extern uint joyGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern uint joyGetPosEx(uint uJoyID, ref JoystickInfoEx pji);

    private readonly record struct JoystickBinding(string Action, int DeviceIndex, int ButtonNumber);

    [StructLayout(LayoutKind.Sequential)]
    private struct JoystickInfoEx
    {
        public uint Size;
        public uint Flags;
        public uint X;
        public uint Y;
        public uint Z;
        public uint R;
        public uint U;
        public uint V;
        public uint Buttons;
        public uint ButtonNumber;
        public uint Pov;
        public uint Reserved1;
        public uint Reserved2;
    }
}

public sealed class GamepadButtonPressedEventArgs : EventArgs
{
    public GamepadButtonPressedEventArgs(int controllerIndex, string button)
    {
        ControllerIndex = controllerIndex;
        Button = button;
    }

    public int ControllerIndex { get; }
    public string Button { get; }
    public string BindingText => $"Gamepad{ControllerIndex + 1}:{Button}";
}

public sealed class JoystickButtonPressedEventArgs : EventArgs
{
    public JoystickButtonPressedEventArgs(int deviceIndex, int buttonNumber, string bindingText)
    {
        DeviceIndex = deviceIndex;
        ButtonNumber = buttonNumber;
        BindingText = bindingText;
    }

    public int DeviceIndex { get; }
    public int ButtonNumber { get; }
    public string BindingText { get; }
}

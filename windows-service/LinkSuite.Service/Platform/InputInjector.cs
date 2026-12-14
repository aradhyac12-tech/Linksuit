using System.Runtime.InteropServices;

namespace LinkSuite.Service.Platform;

/// <summary>
/// Injects mouse and keyboard input via the same user32 SendInput API any input device uses, on the
/// interactive desktop - unlike the Winlogon-only secure desktop LockState/PowerControl's comment
/// describes, the normal desktop accepts synthetic input from any process on the session, so this
/// needs no special privilege. Used both for standalone mouse/keyboard control and for "click-through"
/// on the PC screen-share view (phone taps the mirrored image -> this moves/clicks the real cursor).
/// </summary>
internal static class InputInjector
{
    private const int InputMouse = 0;
    private const int InputKeyboard = 1;

    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseWheel = 0x0800;
    private const uint MouseAbsolute = 0x8000;
    private const uint MouseVirtualDesktop = 0x4000;

    private const uint KeyUp = 0x0002;
    private const uint KeyUnicode = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput mi;
        [FieldOffset(0)] public KeybdInput ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public int type;
        public InputUnion u;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private const int SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77;

    /// <returns>null if ok, otherwise a message for the phone.</returns>
    public static string? MoveOrClick(double normalizedX, double normalizedY, string action, string? button)
    {
        if (normalizedX is < 0 or > 1 || normalizedY is < 0 or > 1)
            return "Coordinates out of range.";

        // SendInput's absolute coordinates are 0..65535 across the *virtual* desktop (all monitors),
        // offset by its origin - using that instead of the primary screen's own bounds keeps this
        // correct on multi-monitor setups where the primary isn't at (0,0).
        var vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var vHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vWidth <= 0 || vHeight <= 0) return "Couldn't read the PC's screen size.";

        // normalizedX/Y are given relative to the *primary* display (what the screen-share frame
        // shows), so convert to a virtual-desktop-relative fraction before scaling to 0..65535.
        var primary = System.Drawing.Screen.PrimaryScreen?.Bounds
            ?? new System.Drawing.Rectangle(0, 0, vWidth, vHeight);
        var absX = primary.Left + normalizedX * primary.Width;
        var absY = primary.Top + normalizedY * primary.Height;
        var fracX = (absX - vLeft) / vWidth;
        var fracY = (absY - vTop) / vHeight;

        var inputs = new List<Input>
        {
            new()
            {
                type = InputMouse,
                u = new InputUnion
                {
                    mi = new MouseInput
                    {
                        dx = (int)Math.Round(Math.Clamp(fracX, 0, 1) * 65535),
                        dy = (int)Math.Round(Math.Clamp(fracY, 0, 1) * 65535),
                        dwFlags = MouseMove | MouseAbsolute | MouseVirtualDesktop
                    }
                }
            }
        };

        switch (action)
        {
            case "move": break;
            case "down": inputs.Add(ClickFlag(button, down: true)); break;
            case "up": inputs.Add(ClickFlag(button, down: false)); break;
            case "click":
                inputs.Add(ClickFlag(button, down: true));
                inputs.Add(ClickFlag(button, down: false));
                break;
            default: return $"Unknown mouse action '{action}'.";
        }

        return Send(inputs) ? null : "The PC rejected the input (nothing focused to receive it?).";
    }

    /// <summary>Relative cursor move (touchpad-style, no screen view needed) plus an optional click.</summary>
    public static string? MoveRelativeOrClick(int dx, int dy, string? clickAction, string? button)
    {
        var inputs = new List<Input>
        {
            new() { type = InputMouse, u = new InputUnion { mi = new MouseInput { dx = dx, dy = dy, dwFlags = MouseMove } } }
        };
        switch (clickAction)
        {
            case null or "": break;
            case "down": inputs.Add(ClickFlag(button, down: true)); break;
            case "up": inputs.Add(ClickFlag(button, down: false)); break;
            case "click":
                inputs.Add(ClickFlag(button, down: true));
                inputs.Add(ClickFlag(button, down: false));
                break;
            default: return $"Unknown mouse action '{clickAction}'.";
        }
        return Send(inputs) ? null : "The PC rejected the input (nothing focused to receive it?).";
    }

    public static string? Scroll(int deltaLines)
    {
        var input = new Input
        {
            type = InputMouse,
            u = new InputUnion { mi = new MouseInput { mouseData = unchecked((uint)(deltaLines * 120)), dwFlags = MouseWheel } }
        };
        return Send(new List<Input> { input }) ? null : "The PC rejected the scroll input.";
    }

    /// <summary>Types literal text (one Unicode keydown+keyup pair per character) - for the on-screen keyboard.</summary>
    public static string? TypeText(string text)
    {
        var inputs = new List<Input>();
        foreach (var ch in text)
        {
            inputs.Add(UnicodeKey(ch, up: false));
            inputs.Add(UnicodeKey(ch, up: true));
        }
        return inputs.Count == 0 || Send(inputs) ? null : "The PC rejected the keystrokes.";
    }

    /// <summary>Presses a named virtual key (e.g. "Enter", "Backspace", "Escape", "Tab", arrows) - for keys with no character.</summary>
    public static string? PressKey(string keyName, string action)
    {
        if (!VirtualKeys.TryGetValue(keyName, out var vk)) return $"Unknown key '{keyName}'.";
        var inputs = action switch
        {
            "down" => new List<Input> { VkKey(vk, up: false) },
            "up" => new List<Input> { VkKey(vk, up: true) },
            "tap" => new List<Input> { VkKey(vk, up: false), VkKey(vk, up: true) },
            _ => null
        };
        if (inputs == null) return $"Unknown key action '{action}'.";
        return Send(inputs) ? null : "The PC rejected the key press.";
    }

    private static Input ClickFlag(string? button, bool down) => new()
    {
        type = InputMouse,
        u = new InputUnion
        {
            mi = new MouseInput
            {
                dwFlags = (button == "right")
                    ? (down ? MouseRightDown : MouseRightUp)
                    : (down ? MouseLeftDown : MouseLeftUp)
            }
        }
    };

    private static Input UnicodeKey(char ch, bool up) => new()
    {
        type = InputKeyboard,
        u = new InputUnion { ki = new KeybdInput { wScan = ch, dwFlags = KeyUnicode | (up ? KeyUp : 0) } }
    };

    private static Input VkKey(ushort vk, bool up) => new()
    {
        type = InputKeyboard,
        u = new InputUnion { ki = new KeybdInput { wVk = vk, dwFlags = up ? KeyUp : 0 } }
    };

    private static bool Send(List<Input> inputs)
    {
        var arr = inputs.ToArray();
        var sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<Input>());
        return sent == arr.Length;
    }

    private static readonly Dictionary<string, ushort> VirtualKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"] = 0x0D, ["Backspace"] = 0x08, ["Tab"] = 0x09, ["Escape"] = 0x1B, ["Space"] = 0x20,
        ["ArrowLeft"] = 0x25, ["ArrowUp"] = 0x26, ["ArrowRight"] = 0x27, ["ArrowDown"] = 0x28,
        ["Delete"] = 0x2E, ["Home"] = 0x24, ["End"] = 0x23, ["PageUp"] = 0x21, ["PageDown"] = 0x22,
        ["Shift"] = 0x10, ["Control"] = 0x11, ["Alt"] = 0x12, ["Meta"] = 0x5B,
    };
}

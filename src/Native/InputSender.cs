using System.Windows.Forms;

namespace GameBridge;

/// <summary>
/// 输入安全阀拒绝发送（窗口找不到 / 抢不到前台）：带机器可读 code，
/// 动作层原样上报，调用方不必解析中文错误串。
/// </summary>
public sealed class InputRejectedException : InvalidOperationException
{
    public InputRejectedException(string message, string code) : base(message) => Code = code;

    public string Code { get; }
}

/// <summary>底层输入：键盘按键、鼠标移动/点击。坐标默认相对游戏客户区。</summary>
public sealed class InputSender
{
    private readonly GameWindow _window;
    private readonly object _lock = new();
    private bool _dryRun;

    public InputSender(GameWindow window, bool dryRun = false)
    {
        _window = window;
        _dryRun = dryRun;
    }

    public bool DryRun
    {
        get => _dryRun;
        set => _dryRun = value;
    }

    /// <summary>按一次键（自动按下+抬起）。</summary>
    public void PressKey(string key, int times = 1, int holdMs = 35)
    {
        int vk = ResolveVirtualKey(key);
        lock (_lock)
        {
            EnsureForeground();
            for (int i = 0; i < times; i++)
            {
                if (_dryRun)
                {
                    BridgeLog.Write($"[dry] key {key} (vk=0x{vk:X2})");
                    continue;
                }

                BridgeLog.Write($"[input] key {key} vk=0x{vk:X2} hold={holdMs}ms");
                SendVk(vk, down: true);
                Thread.Sleep(Math.Max(1, holdMs));
                SendVk(vk, down: false);
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>按住某键一段时间（用于拖动、长按确认）。</summary>
    public void HoldKey(string key, int holdMs)
    {
        int vk = ResolveVirtualKey(key);
        lock (_lock)
        {
            EnsureForeground();
            if (_dryRun)
            {
                BridgeLog.Write($"[dry] hold {key} {holdMs}ms");
                return;
            }

            BridgeLog.Write($"[input] hold {key} vk=0x{vk:X2} {holdMs}ms");
            SendVk(vk, down: true);
            Thread.Sleep(Math.Max(10, holdMs));
            SendVk(vk, down: false);
        }
    }

    /// <summary>移动鼠标到客户区坐标。</summary>
    public void MoveMouse(int x, int y)
    {
        lock (_lock)
        {
            EnsureForeground();
            var (sx, sy) = ToScreen(x, y);
            if (_dryRun)
            {
                BridgeLog.Write($"[dry] move {x},{y} -> screen {sx},{sy}");
                return;
            }
            BridgeLog.Write($"[input] move client={x},{y} screen={sx},{sy}");
            SendMouseMove(sx, sy);
            Thread.Sleep(15);
        }
    }

    /// <summary>在客户区坐标点击。</summary>
    public void Click(int x, int y, string button = "left", int clicks = 1, int holdMs = 30)
    {
        lock (_lock)
        {
            EnsureForeground();
            var (sx, sy) = ToScreen(x, y);
            if (_dryRun)
            {
                BridgeLog.Write($"[dry] click {button} x{clicks} at {x},{y} -> screen {sx},{sy}");
                return;
            }

            BridgeLog.Write($"[input] click {button} x{clicks} client={x},{y} screen={sx},{sy}");
            SendMouseMove(sx, sy);
            Thread.Sleep(30);

            for (int i = 0; i < Math.Max(1, clicks); i++)
            {
                if (button.Equals("right", StringComparison.OrdinalIgnoreCase))
                {
                    SendMouseButton(Native.MOUSEEVENTF_RIGHTDOWN, Native.MOUSEEVENTF_RIGHTUP, holdMs);
                }
                else
                {
                    SendMouseButton(Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP, holdMs);
                }
                Thread.Sleep(40);
            }
        }
    }

    /// <summary>把光标停在客户区坐标（不点击）。</summary>
    public void Hover(int x, int y) => MoveMouse(x, y);

    /// <summary>在客户区坐标滚动鼠标滚轮（notches&gt;0 向下）。</summary>
    public void Wheel(int x, int y, int notches)
    {
        lock (_lock)
        {
            EnsureForeground();
            var (sx, sy) = ToScreen(x, y);
            if (_dryRun)
            {
                BridgeLog.Write($"[dry] wheel {notches} at {x},{y}");
                return;
            }

            BridgeLog.Write($"[input] wheel {notches} client={x},{y} screen={sx},{sy}");
            SendMouseMove(sx, sy);
            Thread.Sleep(30);
            var input = new Native.INPUT
            {
                type = Native.INPUT_MOUSE,
                U = new Native.InputUnion
                {
                    mi = new Native.MOUSEINPUT
                    {
                        mouseData = unchecked((uint)(notches * 120)),
                        dwFlags = Native.MOUSEEVENTF_WHEEL,
                    },
                },
            };
            Native.SendInput(1, new[] { input }, System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>());
            Thread.Sleep(60);
        }
    }

    private (int X, int Y) ToScreen(int x, int y)
    {
        _window.UpdateClientRect();
        return (_window.ClientRect.X + x, _window.ClientRect.Y + y);
    }

    private void EnsureForeground()
    {
        if (!_window.Found)
        {
            _window.Refresh();
        }

        if (!_window.Found)
        {
            throw new InputRejectedException("找不到游戏窗口，已拒绝发送输入", Codes.GameProcessMissing);
        }

        if (!_window.IsForeground() && !_window.Focus())
        {
            // 宁可失败，也不要把按键打到别的窗口里。
            throw new InputRejectedException("无法把游戏窗口切到前台，已拒绝发送输入", Codes.WindowFocusFailed);
        }
    }

    private static void SendVk(int vk, bool down)
    {
        var input = new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            U = new Native.InputUnion
            {
                ki = new Native.KEYBDINPUT
                {
                    wVk = (ushort)vk,
                    wScan = 0,
                    dwFlags = down ? 0u : Native.KEYEVENTF_KEYUP,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };

        Native.SendInput(1, new[] { input }, System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>());
    }

    private static void SendMouseMove(int screenX, int screenY)
    {
        var size = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        int normX = (int)Math.Round(screenX * 65535.0 / Math.Max(1, size.Width - 1));
        int normY = (int)Math.Round(screenY * 65535.0 / Math.Max(1, size.Height - 1));

        var input = new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion
            {
                mi = new Native.MOUSEINPUT
                {
                    dx = normX,
                    dy = normY,
                    mouseData = 0,
                    dwFlags = Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };

        Native.SendInput(1, new[] { input }, System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>());
    }

    private static void SendMouseButton(uint downFlag, uint upFlag, int holdMs)
    {
        var down = new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dwFlags = downFlag } },
        };
        var up = new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dwFlags = upFlag } },
        };

        Native.SendInput(1, new[] { down }, System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>());
        Thread.Sleep(Math.Max(10, holdMs));
        Native.SendInput(1, new[] { up }, System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>());
    }

    /// <summary>把 "E" / "Down" / "D1" / "0x45" 这类写法解析成虚拟键码。</summary>
    public static int ResolveVirtualKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("按键不能为空", nameof(key));
        }

        var k = key.Trim();

        if (k.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return Convert.ToInt32(k, 16);
        }

        if (k.Length == 1)
        {
            char c = k[0];
            if (c is >= '0' and <= '9')
            {
                return 0x30 + (c - '0');
            }
            if (c is >= 'A' and <= 'Z')
            {
                return 0x41 + (c - 'A');
            }
            if (c is >= 'a' and <= 'z')
            {
                return 0x41 + (c - 'a');
            }
        }

        // 兼容 "D1" 这种数字键写法
        if (k.Length == 2 && (k[0] == 'D' || k[0] == 'd') && char.IsDigit(k[1]))
        {
            return 0x30 + (k[1] - '0');
        }

        if (Enum.TryParse<Keys>(k, ignoreCase: true, out var keys))
        {
            return (int)keys;
        }

        throw new ArgumentException($"不认识的按键: {key}");
    }
}

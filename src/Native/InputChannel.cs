using System.Runtime.InteropServices;

namespace GameBridge;

/// <summary>输入操作类别。自动回退按类别记账：哪一类后台走不通就只回退那一类，不牵连其它。</summary>
public enum InputOpKind
{
    Move,
    Button,
    Wheel,
    Key,
}

/// <summary>
/// 输入通道选择：
/// - <see cref="Post"/>：只投递窗口消息，**不抢前台、不动物理光标**（默认候选）；
/// - <see cref="SendInput"/>：全局注入，要求窗口在前台（旧行为，会抢前台+移动光标）；
/// - <see cref="Auto"/>：先 Post，某类操作连续未验证就只把该类回退到 SendInput（日志会记）。
/// </summary>
public enum InputMode
{
    Auto,
    Post,
    SendInput,
}

/// <summary>
/// 一路输入通道。<b>坐标一律是客户区坐标</b>：后台通道直接塞进 lParam，SendInput 通道负责换算成屏幕坐标。
/// 实现里禁止出现 SetCursorPos / ClipCursor / ShowCursor —— 后台通道的意义就是不碰这些东西。
/// </summary>
public interface IInputChannel
{
    /// <summary>通道名（日志与 /api/status 上报用）。</summary>
    string Name { get; }

    /// <summary>发送前是否必须把窗口切到前台。</summary>
    bool NeedsForeground { get; }

    void Move(IntPtr hwnd, int clientX, int clientY);

    void Button(IntPtr hwnd, int clientX, int clientY, bool right, bool down);

    void Wheel(IntPtr hwnd, int clientX, int clientY, int notches);

    void Key(IntPtr hwnd, int vk, bool down);
}

/// <summary>
/// 窗口消息参数合成。全是纯函数（除了取扫描码），不碰任何窗口，单测直接断言数值。
/// </summary>
public static class MessageParams
{
    /// <summary>滚轮一格的标准增量。</summary>
    public const int WheelDelta = 120;

    /// <summary>
    /// WM_KEYDOWN/WM_KEYUP 的 lParam：
    /// 重复次数(bit 0-15) | 扫描码(bit 16-23) | 扩展键(bit 24) | 上下文(bit 29) | 原状态(bit 30) | 转换态(bit 31)。
    /// </summary>
    public static IntPtr Key(int vk, bool up)
    {
        uint scan = Native.MapVirtualKey((uint)vk, 0) & 0xFF;
        uint value = 1u; // 重复次数 = 1
        value |= scan << 16;
        if (IsExtended(vk))
        {
            value |= 1u << 24;
        }

        if (up)
        {
            value |= 1u << 30;
            value |= 1u << 31;
        }

        return new IntPtr(unchecked((int)value));
    }

    /// <summary>鼠标消息 lParam：低 16 位 x、高 16 位 y（客户区坐标）。</summary>
    public static IntPtr Mouse(int x, int y) => MakeLParam(x, y);

    /// <summary>WM_MOUSEWHEEL 的 wParam：高 16 位是带符号增量（一格 120）；低 16 位是按键状态，这里给 0。</summary>
    public static IntPtr WheelWParam(int notches)
    {
        short delta = (short)(notches * WheelDelta);
        return new IntPtr(unchecked((int)((uint)(ushort)delta << 16)));
    }

    public static IntPtr MakeLParam(int lo, int hi) =>
        new(unchecked((int)(((uint)(ushort)lo) | ((uint)(ushort)hi << 16))));

    /// <summary>需要打扩展位（bit 24）的键：方向键、Home/End/PgUp/PgDn/Ins/Del、小键盘除号、右 Ctrl/Alt、主 Enter。</summary>
    private static bool IsExtended(int vk) => vk is 0x21 or 0x22 or 0x23 or 0x24
        or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x6F or 0x0D or 0xA3 or 0xA5;
}

/// <summary>后台通道：PostMessage 投递 WM_*，不激活窗口、不移动系统光标。</summary>
public sealed class PostMessageChannel : IInputChannel
{
    public PostMessageChannel(GameWindow window) => Window = window;

    public GameWindow Window { get; }

    public string Name => "post";

    public bool NeedsForeground => false;

    public void Move(IntPtr hwnd, int clientX, int clientY) =>
        Post(hwnd, Native.WM_MOUSEMOVE, IntPtr.Zero, MessageParams.Mouse(clientX, clientY));

    public void Button(IntPtr hwnd, int clientX, int clientY, bool right, bool down)
    {
        uint msg = right
            ? (down ? Native.WM_RBUTTONDOWN : Native.WM_RBUTTONUP)
            : (down ? Native.WM_LBUTTONDOWN : Native.WM_LBUTTONUP);
        IntPtr wparam = down
            ? new IntPtr(right ? Native.MK_RBUTTON : Native.MK_LBUTTON)
            : IntPtr.Zero;
        Post(hwnd, msg, wparam, MessageParams.Mouse(clientX, clientY));
    }

    public void Wheel(IntPtr hwnd, int clientX, int clientY, int notches)
    {
        // WM_MOUSEWHEEL 的 lParam 是**屏幕**坐标（唯一一个不吃客户区坐标的鼠标消息）。
        var pt = new Native.POINT { X = clientX, Y = clientY };
        Native.ClientToScreen(hwnd, ref pt);
        Post(hwnd, Native.WM_MOUSEWHEEL, MessageParams.WheelWParam(notches), MessageParams.Mouse(pt.X, pt.Y));
    }

    public void Key(IntPtr hwnd, int vk, bool down) =>
        Post(hwnd, down ? Native.WM_KEYDOWN : Native.WM_KEYUP, new IntPtr(vk), MessageParams.Key(vk, down));

    private static void Post(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam)
    {
        if (hwnd == IntPtr.Zero)
        {
            throw new InputRejectedException("窗口句柄为空，无法投递消息", Codes.GameProcessMissing);
        }

        if (!Native.PostMessage(hwnd, msg, wparam, lparam))
        {
            int err = Marshal.GetLastWin32Error();
            // 常见原因：UIPI（完整性级别不够）、窗口已销毁、消息被过滤。
            throw new InputRejectedException(
                $"后台通道投递失败 (msg=0x{msg:X4}, err={err})", Codes.InputChannelFailed);
        }
    }
}

/// <summary>
/// 自动回退策略：按操作类别累计"发了输入但没观测到转换"的次数，连续 <see cref="Threshold"/> 次
/// 就把该类标记为必须走 SendInput。按类别分开记账，避免一类失效牵连全部操作。
/// </summary>
public sealed class FallbackPolicy
{
    public const int Threshold = 2;

    private readonly Dictionary<InputOpKind, int> _counts = new();

    /// <summary>记一次结果；返回 true 表示"本次刚好触发回退"（只触发一次，调用方据此打日志/计数）。</summary>
    public bool Record(InputOpKind kind, bool verified)
    {
        if (verified)
        {
            _counts.Remove(kind);
            return false;
        }

        int count = (_counts.TryGetValue(kind, out int c) ? c : 0) + 1;
        _counts[kind] = count;
        return count == Threshold;
    }

    public int CountOf(InputOpKind kind) => _counts.TryGetValue(kind, out int c) ? c : 0;

    public void Reset() => _counts.Clear();
}

/// <summary>全局注入通道：SendInput，要求窗口在前台（会抢前台并移动物理光标）。</summary>
public sealed class SendInputChannel : IInputChannel
{
    public SendInputChannel(GameWindow window) => Window = window;

    public GameWindow Window { get; }

    public string Name => "sendinput";

    public bool NeedsForeground => true;

    public void Move(IntPtr hwnd, int clientX, int clientY)
    {
        EnsureForeground();
        (int sx, int sy) = ToScreen(clientX, clientY);
        SendMouseMove(sx, sy);
    }

    public void Button(IntPtr hwnd, int clientX, int clientY, bool right, bool down)
    {
        EnsureForeground();
        uint flag = right
            ? (down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP)
            : (down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP);

        var input = new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dwFlags = flag } },
        };
        Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>());
    }

    public void Wheel(IntPtr hwnd, int clientX, int clientY, int notches)
    {
        EnsureForeground();
        (int sx, int sy) = ToScreen(clientX, clientY);
        SendMouseMove(sx, sy);
        Thread.Sleep(30);

        var input = new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion
            {
                mi = new Native.MOUSEINPUT
                {
                    mouseData = unchecked((uint)(notches * MessageParams.WheelDelta)),
                    dwFlags = Native.MOUSEEVENTF_WHEEL,
                },
            },
        };
        Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>());
    }

    public void Key(IntPtr hwnd, int vk, bool down)
    {
        EnsureForeground();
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
        Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>());
    }

    /// <summary>窗口必须在前台，否则拒绝发送（宁可失败也不要把按键打进别的窗口）。</summary>
    public void EnsureForeground()
    {
        GameWindow window = Window;
        if (!window.Found)
        {
            window.Refresh();
        }

        if (!window.Found)
        {
            throw new InputRejectedException("找不到游戏窗口，已拒绝发送输入", Codes.GameProcessMissing);
        }

        if (!window.IsForeground() && !window.Focus())
        {
            throw new InputRejectedException("无法把游戏窗口切到前台，已拒绝发送输入", Codes.WindowFocusFailed);
        }
    }

    private (int X, int Y) ToScreen(int x, int y)
    {
        Window.UpdateClientRect();
        return (Window.ClientRect.X + x, Window.ClientRect.Y + y);
    }

    private static void SendMouseMove(int screenX, int screenY)
    {
        var size = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                   ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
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

        Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>());
    }
}

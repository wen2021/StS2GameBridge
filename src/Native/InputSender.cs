using System.Windows.Forms;

namespace GameBridge;

/// <summary>
/// 输入安全阀拒绝发送（窗口找不到 / 抢不到前台 / 后台投递失败）：带机器可读 code，
/// 动作层原样上报，调用方不必解析中文错误串。
/// </summary>
public sealed class InputRejectedException : InvalidOperationException
{
    public InputRejectedException(string message, string code) : base(message) => Code = code;

    public string Code { get; }
}

/// <summary>
/// 输入门面：键盘按键、鼠标移动/点击、滚轮。坐标一律是**客户区坐标**。
///
/// 默认走后台通道（PostMessage）：不激活窗口、不移动物理光标，你可以同时用电脑。
/// 某类操作连续两次"发了输入但没观测到转换"时，<see cref="InputMode.Auto"/> 只把**那一类**
/// 回退到 SendInput（会抢前台/光标），并写日志、在 /api/status 里暴露回退计数。
/// </summary>
public sealed class InputSender
{
    private readonly object _lock = new();
    private readonly PostMessageChannel _post;
    private readonly SendInputChannel _sendInput;
    private readonly FallbackPolicy _fallback = new();
    private readonly HashSet<InputOpKind> _forcedSendInput = new();

    private InputMode _mode = InputMode.Auto;
    private bool _dryRun;
    private InputOpKind? _lastOp;
    private int _fallbacks;

    public InputSender(GameWindow window, bool dryRun = false)
    {
        Window = window;
        _post = new PostMessageChannel(window);
        _sendInput = new SendInputChannel(window);
        _dryRun = dryRun;
    }

    public GameWindow Window { get; }

    public bool DryRun
    {
        get => _dryRun;
        set => _dryRun = value;
    }

    public InputMode Mode
    {
        get => _mode;
        set
        {
            lock (_lock)
            {
                _mode = value;
                _forcedSendInput.Clear();
                _fallback.Reset();
            }
        }
    }

    /// <summary>自动回退发生次数（供 /api/status 诊断）。</summary>
    public int Fallbacks => _fallbacks;

    /// <summary>已被迫回退到 SendInput 的操作类别。</summary>
    public string[] ForcedOps
    {
        get
        {
            lock (_lock)
            {
                return _forcedSendInput.Select(k => k.ToString()).OrderBy(s => s).ToArray();
            }
        }
    }

    /// <summary>当前实际生效的通道名（Auto 下按"按钮"类取，仅用于上报）。</summary>
    public string ChannelName => Resolve(InputOpKind.Button).Name;

    /// <summary>按一次键（自动按下+抬起）。</summary>
    public void PressKey(string key, int times = 1, int holdMs = 35)
    {
        int vk = ResolveVirtualKey(key);
        lock (_lock)
        {
            for (int i = 0; i < Math.Max(1, times); i++)
            {
                Send(InputOpKind.Key, $"key {key} vk=0x{vk:X2} hold={holdMs}ms", c => c.Key(Window.Handle, vk, down: true));
                Thread.Sleep(Math.Max(1, holdMs));
                Send(InputOpKind.Key, $"key {key} vk=0x{vk:X2} up", c => c.Key(Window.Handle, vk, down: false));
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
            Send(InputOpKind.Key, $"hold {key} vk=0x{vk:X2} {holdMs}ms", c => c.Key(Window.Handle, vk, down: true));
            Thread.Sleep(Math.Max(10, holdMs));
            Send(InputOpKind.Key, $"hold {key} up", c => c.Key(Window.Handle, vk, down: false));
        }
    }

    /// <summary>移动鼠标到客户区坐标。</summary>
    public void MoveMouse(int x, int y)
    {
        lock (_lock)
        {
            Send(InputOpKind.Move, $"move client={x},{y}", c => c.Move(Window.Handle, x, y));
            Thread.Sleep(15);
        }
    }

    /// <summary>在客户区坐标点击。</summary>
    public void Click(int x, int y, string button = "left", int clicks = 1, int holdMs = 30)
    {
        bool right = button.Equals("right", StringComparison.OrdinalIgnoreCase);
        lock (_lock)
        {
            // 先移动再按：出牌逻辑依赖"移动"把输入设备切到鼠标模式，两步都不能省。
            Send(InputOpKind.Move, $"move client={x},{y}", c => c.Move(Window.Handle, x, y));
            Thread.Sleep(30);

            for (int i = 0; i < Math.Max(1, clicks); i++)
            {
                Send(InputOpKind.Button, $"click {button} down at {x},{y}",
                    c => c.Button(Window.Handle, x, y, right, down: true));
                Thread.Sleep(Math.Max(10, holdMs));
                Send(InputOpKind.Button, $"click {button} up at {x},{y}",
                    c => c.Button(Window.Handle, x, y, right, down: false));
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
            Send(InputOpKind.Wheel, $"wheel {notches} at {x},{y}",
                c => c.Wheel(Window.Handle, x, y, notches));
            Thread.Sleep(60);
        }
    }

    /// <summary>
    /// 动作层回报结果：<paramref name="inputSent"/> 为 false（例如 stale/not_ready 没发输入）时不计账。
    /// 连续两次"发了输入但没观测到转换"就把该类别标为必须走 SendInput。
    /// </summary>
    public void ReportOutcome(bool inputSent, bool verified)
    {
        lock (_lock)
        {
            InputOpKind? kind = _lastOp;
            _lastOp = null;
            if (!inputSent || kind is null || _mode != InputMode.Auto)
            {
                return;
            }

            if (_forcedSendInput.Contains(kind.Value))
            {
                return;
            }

            if (!_fallback.Record(kind.Value, verified))
            {
                return;
            }

            _forcedSendInput.Add(kind.Value);
            _fallbacks++;
            BridgeLog.Write($"[input] 后台通道对 {kind} 连续 {FallbackPolicy.Threshold} 次未验证，"
                            + "该类操作回退到 SendInput（会抢前台并移动光标）");
        }
    }

    private IInputChannel Resolve(InputOpKind kind) => _mode switch
    {
        InputMode.Post => _post,
        InputMode.SendInput => _sendInput,
        _ => _forcedSendInput.Contains(kind) ? _sendInput : _post,
    };

    /// <summary>调用方必须已持有 <see cref="_lock"/>。</summary>
    private void Send(InputOpKind kind, string detail, Action<IInputChannel> body)
    {
        IInputChannel channel = Resolve(kind);
        _lastOp = kind;

        if (!Window.Found)
        {
            Window.Refresh();
        }

        if (!Window.Found)
        {
            throw new InputRejectedException("找不到游戏窗口，已拒绝发送输入", Codes.GameProcessMissing);
        }

        if (_dryRun)
        {
            BridgeLog.Write($"[dry] {channel.Name} {kind} {detail}");
            return;
        }

        BridgeLog.Write($"[input] {channel.Name} {kind} {detail}");
        body(channel);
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

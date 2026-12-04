using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace GameBridge;

/// <summary>
/// 本地 HTTP 接口层：把游戏操作暴露成 JSON 接口。
/// 只用 TcpListener 手写最小 HTTP/1.1，避免 HttpListener 的 URL ACL 限制（普通用户即可监听 127.0.0.1）。
///
/// 路由：
///   GET  /                     接口清单
///   GET  /api/status           窗口/进程状态
///   POST /api/capture          截屏（客户区），返回 PNG 路径
///   POST /api/input/key        {"key":"E","times":1,"holdMs":35}
///   POST /api/input/hold       {"key":"Space","ms":800}
///   POST /api/input/click      {"x":100,"y":200,"button":"left","clicks":1}
///   POST /api/input/move       {"x":100,"y":200}
///   POST /api/action/select    {"index":0}
///   POST /api/action/release   {}
///   POST /api/action/target    {"steps":1}
///   POST /api/action/play      {"index":0,"target":0}
///   POST /api/action/endturn   {}
///   POST /api/action/confirm | cancel | select | map   {}
///   POST /api/action/keys      {"keys":["1","Down"],"gapMs":120}
///   GET  /api/state            全量战斗快照（ClrMD 只读）
///   GET  /api/enemies          敌人定位子集 {ok,enemies}
///   POST /api/action/play-sequence  {"steps":[...],"stepDelayMs":450,"stopOnFail":true,"dryRun":false}
/// </summary>
public sealed class BridgeServer : IDisposable
{
    private readonly GameWindow _window;
    private readonly InputSender _input;
    private readonly GameActions _actions;
    private readonly IStateReader _state;
    private readonly SequencePlayer _sequence;
    private readonly IRunStateReader? _run;
    private readonly RunActions? _runActions;
    private readonly DecisionActions? _decisions;
    private readonly CardTextService? _cardText;
    private readonly LocTextService? _text;
    /// <summary>observe 短文本本地化（角色名 / 卡牌奖励替代按钮名）；PCK 不可用时为 null。</summary>
    private readonly Func<string, string, string?>? _localize;
    private readonly Func<string>? _diagnose;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = false,
        // CombatSnapshot 等 record 属性是 PascalCase，契约要求 camelCase。
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // 本地化文本是中文且含 +/ 等符号：UnsafeRelaxed 不做 HTML 安全转义，文本才可读。
        // 本接口只给本机调用方（脚本/LLM），响应不直接拼进网页。
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly JsonSerializerOptions BodyJson = new() { PropertyNameCaseInsensitive = true };

    public BridgeServer(GameWindow window, InputSender input, GameActions actions, IStateReader state, int port,
        IRunStateReader? run = null, LocStore? loc = null, Func<string>? diagnose = null)
    {
        _window = window;
        _input = input;
        _actions = actions;
        _state = state;
        _sequence = new SequencePlayer(state, new GameActionsExecutor(actions, input, window));
        _run = run;
        _cardText = loc is null ? null : new CardTextService(loc, state);
        _text = loc is null ? null : new LocTextService(loc, state);
        _localize = _text is null ? null : _text.Lookup;
        _diagnose = diagnose;
        _runActions = run is null ? null : new RunActions(run, input);
        _decisions = run is null
            ? null
            : new DecisionActions(run, state, _runActions!, _sequence,
                run is IMapReader mapReader ? new MapActions(mapReader, input) : null,
                new ScreenActions(run, input), _localize);
        _listener = new TcpListener(IPAddress.Loopback, port);
        Port = port;
    }

    public int Port { get; }

    public void Start()
    {
        _listener.Start();
        BridgeLog.Write($"HTTP 接口已启动: http://127.0.0.1:{Port}/");
        Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                BridgeLog.Write("accept 失败: " + e.Message);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        using (var stream = client.GetStream())
        {
            try
            {
                var request = await ReadRequestAsync(stream);
                if (request == null)
                {
                    return;
                }

                long started = Environment.TickCount64;
                var (status, payload) = Dispatch(request);
                BridgeLog.Write($"[http] {request.Method} {request.Path} body={Shorten(request.Body)} "
                                + $"-> {status} ({Environment.TickCount64 - started}ms)");
                var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, _json));
                var header = $"HTTP/1.1 {status}\r\n" +
                             "Content-Type: application/json; charset=utf-8\r\n" +
                             $"Content-Length: {body.Length}\r\n" +
                             "Connection: close\r\n\r\n";
                var head = Encoding.ASCII.GetBytes(header);
                await stream.WriteAsync(head);
                await stream.WriteAsync(body);
                await stream.FlushAsync();
            }
            catch (Exception e)
            {
                BridgeLog.Write("请求处理失败: " + e.Message);
            }
        }
    }

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[4096];

        // 读取到 \r\n\r\n
        while (true)
        {
            int n = await stream.ReadAsync(chunk);
            if (n <= 0)
            {
                return null;
            }

            buffer.Write(chunk, 0, n);
            var text = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0)
            {
                if (buffer.Length > 64 * 1024)
                {
                    return null;
                }
                continue;
            }

            var headersText = text[..headerEnd];
            var lines = headersText.Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length < 2)
            {
                return null;
            }

            var request = new HttpRequest
            {
                Method = parts[0].ToUpperInvariant(),
                Path = parts[1],
            };

            int contentLength = 0;
            foreach (var line in lines.Skip(1))
            {
                int idx = line.IndexOf(':');
                if (idx <= 0)
                {
                    continue;
                }

                var name = line[..idx].Trim();
                var value = line[(idx + 1)..].Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(value, out contentLength);
                }
            }

            int bodyStart = Encoding.ASCII.GetByteCount(text[..(headerEnd + 4)]);
            int bodyAvailable = (int)buffer.Length - bodyStart;
            while (bodyAvailable < contentLength)
            {
                int n2 = await stream.ReadAsync(chunk);
                if (n2 <= 0)
                {
                    break;
                }
                buffer.Write(chunk, 0, n2);
                bodyAvailable = (int)buffer.Length - bodyStart;
            }

            if (contentLength > 0 && buffer.Length > bodyStart)
            {
                var raw = buffer.GetBuffer();
                request.Body = Encoding.UTF8.GetString(raw, bodyStart, Math.Min(contentLength, (int)buffer.Length - bodyStart));
            }

            return request;
        }
    }

    private (int Status, object Payload) Dispatch(HttpRequest request)
    {
        try
        {
            var path = request.Path;
            var query = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            int q = path.IndexOf('?');
            if (q >= 0)
            {
                ParseQuery(path[(q + 1)..], query);
                path = path[..q];
            }

            _window.Refresh();

            switch (path)
            {
                case "/":
                    return (200, new
                    {
                        ok = true,
                        endpoints = new[]
                        {
                            "GET /api/status",
                            "POST /api/focus",
                            "POST /api/capture",
                            "POST /api/input/key",
                            "POST /api/input/hold",
                            "POST /api/input/click",
                            "POST /api/input/move",
                            "POST /api/action/select",
                            "POST /api/action/release",
                            "POST /api/action/target",
                            "POST /api/action/play",
                            "POST /api/action/play-at",
                            "POST /api/action/endturn",
                            "POST /api/action/confirm",
                            "POST /api/action/cancel",
                            "POST /api/action/map",
                            "POST /api/action/keys",
                            "GET /api/state",
                            "GET /api/enemies",
                            "GET /api/piles",
                            "POST /api/action/play-sequence",
                            "GET /api/run",
                            "GET /api/map",
                            "GET /api/observe",
                            "POST /api/act",
                            "POST /api/action/pick-reward",
                            "POST /api/action/skip-rewards",
                            "POST /api/action/pick-card-reward",
                            "GET /api/card-text",
                            "GET /api/text",
                            "GET /api/diagnose",
                        },
                    });

                case "/api/status":
                    return (200, new
                    {
                        ok = true,
                        found = _window.Found,
                        pid = _window.ProcessId,
                        hwnd = _window.Handle.ToInt64(),
                        title = _window.Title,
                        client = new
                        {
                            x = _window.ClientRect.X,
                            y = _window.ClientRect.Y,
                            w = _window.ClientRect.Width,
                            h = _window.ClientRect.Height,
                        },
                        foreground = _window.IsForeground(),
                        dryRun = _input.DryRun,
                    });

                case "/api/capture":
                {
                    var args = ParseBody(request.Body);
                    if (GetBool(args, "focus"))
                    {
                        _window.Focus();
                        Thread.Sleep(150);
                    }
                    var file = GetString(args, "path") ?? Path.Combine(AppContext.BaseDirectory, "captures", $"shot-{DateTime.Now:HHmmss-fff}.png");
                    var saved = ScreenCapture.CaptureToPng(_window, file);
                    return (200, new { ok = true, file = saved });
                }

                case "/api/focus":
                {
                    bool ok = _window.Focus();
                    return (200, new { ok, focused = _window.IsForeground() });
                }

                case "/api/input/key":
                {
                    var args = ParseBody(request.Body);
                    var key = GetString(args, "key") ?? throw new ArgumentException("缺少 key");
                    int times = GetInt(args, "times") ?? 1;
                    int holdMs = GetInt(args, "holdMs") ?? 35;
                    _input.PressKey(key, times, holdMs);
                    return (200, new { ok = true, key, times, holdMs });
                }

                case "/api/input/hold":
                {
                    var args = ParseBody(request.Body);
                    var key = GetString(args, "key") ?? throw new ArgumentException("缺少 key");
                    int ms = GetInt(args, "ms") ?? 500;
                    _input.HoldKey(key, ms);
                    return (200, new { ok = true, key, ms });
                }

                case "/api/input/click":
                {
                    var args = ParseBody(request.Body);
                    int x = GetInt(args, "x") ?? throw new ArgumentException("缺少 x");
                    int y = GetInt(args, "y") ?? throw new ArgumentException("缺少 y");
                    var button = GetString(args, "button") ?? "left";
                    int clicks = GetInt(args, "clicks") ?? 1;
                    _input.Click(x, y, button, clicks);
                    return (200, new { ok = true, x, y, button, clicks });
                }

                case "/api/input/move":
                {
                    var args = ParseBody(request.Body);
                    int x = GetInt(args, "x") ?? throw new ArgumentException("缺少 x");
                    int y = GetInt(args, "y") ?? throw new ArgumentException("缺少 y");
                    _input.MoveMouse(x, y);
                    return (200, new { ok = true, x, y });
                }

                case "/api/action/select":
                {
                    var args = ParseBody(request.Body);
                    int index = GetInt(args, "index") ?? throw new ArgumentException("缺少 index");
                    _actions.SelectCard(index);
                    return (200, new { ok = true, index });
                }

                case "/api/action/release":
                    _actions.ReleaseCard();
                    return (200, new { ok = true });

                case "/api/action/target":
                {
                    var args = ParseBody(request.Body);
                    int steps = GetInt(args, "steps") ?? 1;
                    _actions.MoveTarget(steps);
                    return (200, new { ok = true, steps });
                }

                case "/api/action/play":
                {
                    var args = ParseBody(request.Body);
                    int index = GetInt(args, "index") ?? throw new ArgumentException("缺少 index");
                    int target = GetInt(args, "target") ?? 0;
                    int wait = GetInt(args, "waitMs") ?? 180;
                    _actions.PlayCard(index, target, wait);
                    return (200, new { ok = true, index, target });
                }

                case "/api/action/play-at":
                {
                    var args = ParseBody(request.Body);
                    int index = GetInt(args, "index") ?? throw new ArgumentException("缺少 index");
                    int x = GetInt(args, "x") ?? throw new ArgumentException("缺少 x");
                    int y = GetInt(args, "y") ?? throw new ArgumentException("缺少 y");
                    int wait = GetInt(args, "waitMs") ?? 450;
                    _actions.PlayCardAt(index, x, y, wait);
                    return (200, new { ok = true, index, x, y });
                }

                case "/api/action/endturn":
                    _actions.EndTurn();
                    return (200, new { ok = true });

                case "/api/action/confirm":
                    _actions.Confirm();
                    return (200, new { ok = true });

                case "/api/action/cancel":
                    _actions.Cancel();
                    return (200, new { ok = true });

                case "/api/action/map":
                    _actions.OpenMap();
                    return (200, new { ok = true });

                case "/api/action/keys":
                {
                    var args = ParseBody(request.Body);
                    if (!args.TryGetValue("keys", out var raw) || raw.ValueKind != JsonValueKind.Array)
                    {
                        throw new ArgumentException("缺少 keys 数组");
                    }

                    var keys = raw.EnumerateArray().Select(e => e.GetString() ?? "").Where(k => k.Length > 0).ToList();
                    int gap = GetInt(args, "gapMs") ?? 120;
                    _actions.PressSequence(keys, gap);
                    return (200, new { ok = true, keys, gapMs = gap });
                }

                case "/api/state":
                    // 快照自带 ok/error；读取失败时 Ok=false，不返回半真半假数据。
                    return (200, _state.Read());

                case "/api/enemies":
                {
                    var snap = _state.Read();
                    if (!snap.Ok)
                    {
                        return (200, new { ok = false, error = snap.Error ?? "state read failed" });
                    }
                    return (200, new { ok = true, enemies = snap.Enemies });
                }

                case "/api/piles":
                {
                    if (_state is not IPileReader piles)
                    {
                        return (200, new { ok = false, error = "pile reader not configured" });
                    }
                    return (200, piles.ReadPiles());
                }

                case "/api/action/play-sequence":
                {
                    if (string.IsNullOrWhiteSpace(request.Body))
                    {
                        throw new ArgumentException("缺少请求体 {steps:[...]}");
                    }
                    var seq = JsonSerializer.Deserialize<SequenceRequest>(request.Body, BodyJson)
                              ?? throw new ArgumentException("请求体解析为空");
                    return (200, _sequence.Play(seq));
                }

                case "/api/diagnose":
                {
                    if (_diagnose is null)
                    {
                        return (200, new { ok = false, error = "diagnose not configured" });
                    }
                    return (200, new { ok = true, text = _diagnose() });
                }

                case "/api/run":
                {
                    if (_run is null)
                    {
                        return (200, new { ok = false, error = "run reader not configured" });
                    }
                    // 快照自带 ok/error；读取失败不返回半真半假数据。
                    return (200, _run.ReadRun());
                }

                case "/api/map":
                {
                    if (_run is not IMapReader mapReader)
                    {
                        throw new InvalidOperationException("map reader not configured");
                    }
                    MapSnapshot map = mapReader.ReadMap();
                    return map.Ok ? (200, map) : (400, map);
                }

                case "/api/observe":
                {
                    if (_run is null)
                    {
                        return (200, ObserveSnapshot.Failure("run reader not configured"));
                    }
                    return (200, ObserveView.Build(_run.ReadRun(), _localize));
                }

                case "/api/act":
                {
                    if (_decisions is null)
                    {
                        throw new InvalidOperationException("decision layer not configured (run reader missing)");
                    }
                    var args = ParseBody(request.Body);
                    string id = GetString(args, "id") ?? throw new ArgumentException("缺少 id");
                    string? target = GetString(args, "target");
                    // 可选：调用方带上 observe 里的 stateVersion（"0x…" 字符串或数字都接受），世界变了直接 stale_choice。
                    string? version = args.TryGetValue("version", out JsonElement rawVersion)
                        ? rawVersion.ValueKind switch
                        {
                            JsonValueKind.String => rawVersion.GetString(),
                            JsonValueKind.Number => rawVersion.GetRawText(),
                            _ => null,
                        }
                        : null;
                    return (200, _decisions.Act(id, target, version));
                }

                case "/api/card-text":
                    return (200, BuildCardText(query));

                case "/api/text":
                    return (200, BuildText(query));

                case "/api/action/pick-reward":
                {
                    var args = ParseBody(request.Body);
                    int index = GetInt(args, "index") ?? throw new ArgumentException("缺少 index");
                    return (200, RequireRunActions().PickReward(index));
                }
                case "/api/action/skip-rewards":
                    return (200, RequireRunActions().SkipRewards());

                case "/api/action/pick-card-reward":
                {
                    var args = ParseBody(request.Body);
                    int index = GetInt(args, "index") ?? throw new ArgumentException("缺少 index");
                    return (200, RequireRunActions().PickCardReward(index));
                }

                default:
                    return (404, new { ok = false, error = "unknown endpoint: " + path });
            }
        }
        catch (Exception e)
        {
            return (400, new { ok = false, error = e.Message });
        }
    }

    private RunActions RequireRunActions()
        => _runActions ?? throw new InvalidOperationException("run actions not configured (reader missing)");

    // ---- GET /api/card-text -------------------------------------------------

    /// <summary>
    /// 按需查卡牌文本：文本来自 PCK（进程内缓存整张表），变量按实例实时替换。
    /// 参数：id/ids（逗号分隔）、uid（可重复，十进制或 0x 十六进制）、lang、upgraded、raw、vars。
    /// 缺 id 与 uid 报错；文本找不到返回 found=false，绝不编造。
    /// </summary>
    private CardTextResponse BuildCardText(Dictionary<string, List<string>> query)
    {
        if (_cardText is null)
        {
            return new CardTextResponse { Ok = false, Error = "loc store not configured", Source = "none" };
        }

        var ids = new List<string>();
        foreach (string name in new[] { "id", "ids" })
        {
            if (!query.TryGetValue(name, out List<string>? values))
            {
                continue;
            }

            foreach (string value in values)
            {
                foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    ids.Add(part);
                }
            }
        }

        var uids = new List<ulong>();
        if (query.TryGetValue("uid", out List<string>? uidValues))
        {
            foreach (string value in uidValues)
            {
                if (CardTextService.TryParseUid(value, out ulong addr))
                {
                    uids.Add(addr);
                }
            }
        }

        return _cardText.Query(new CardTextQuery
        {
            Ids = ids,
            Uids = uids,
            Lang = QueryOne(query, "lang"),
            Upgraded = IsTrue(QueryOne(query, "upgraded")),
            Raw = IsTrue(QueryOne(query, "raw")),
            Vars = CardTextService.ParseVarSpec(QueryOne(query, "vars")),
        });
    }

    private static string? QueryOne(Dictionary<string, List<string>> query, string name)
        => query.TryGetValue(name, out List<string>? values) && values.Count > 0 ? values[0] : null;

    // ---- GET /api/text ------------------------------------------------------

    /// <summary>
    /// 按 loc key 查任意表文本（事件选项/遗物/药水/能力/卡牌）。
    /// 参数：key/keys（逗号分隔）、lang、table=cards|relics|potions|powers|events|all、raw、vars。
    /// </summary>
    private TextLookupResponse BuildText(Dictionary<string, List<string>> query)
    {
        if (_text is null)
        {
            return new TextLookupResponse { Ok = false, Error = "loc store not configured" };
        }

        var keys = new List<string>();
        foreach (string name in new[] { "key", "keys" })
        {
            if (!query.TryGetValue(name, out List<string>? values))
            {
                continue;
            }

            foreach (string value in values)
            {
                foreach (string part in value.Split(',',
                             StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    keys.Add(part);
                }
            }
        }

        return _text.Query(new TextQuery
        {
            Keys = keys,
            Lang = QueryOne(query, "lang"),
            Table = QueryOne(query, "table") ?? "all",
            Raw = IsTrue(QueryOne(query, "raw")),
            Vars = CardTextService.ParseVarSpec(QueryOne(query, "vars")),
        });
    }

    private static bool IsTrue(string? value)
        => value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>解析 URL query（a=b&amp;c=d），值做 URL 解码；同名键保留全部值。</summary>
    private static void ParseQuery(string raw, Dictionary<string, List<string>> into)
    {
        foreach (string pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = eq < 0 ? pair : pair[..eq];
            string value = eq < 0 ? "" : pair[(eq + 1)..];
            key = Uri.UnescapeDataString(key.Replace('+', ' '));
            value = Uri.UnescapeDataString(value.Replace('+', ' '));
            if (key.Length == 0)
            {
                continue;
            }

            if (!into.TryGetValue(key, out List<string>? list))
            {
                list = new List<string>();
                into[key] = list;
            }

            list.Add(value);
        }
    }

    /// <summary>日志里截断请求体，避免整段 JSON 刷屏。</summary>
    private static string Shorten(string? body, int max = 240)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "-";
        }
        string flat = body.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..max] + "...";
    }

    private static Dictionary<string, JsonElement> ParseBody(string? body)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(body))
        {
            return result;
        }

        using var doc = JsonDocument.Parse(body);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            result[prop.Name] = prop.Value.Clone();
        }
        return result;
    }

    private static string? GetString(Dictionary<string, JsonElement> args, string name)
        => args.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(Dictionary<string, JsonElement> args, string name)
    {
        if (!args.TryGetValue(name, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetInt32(),
            JsonValueKind.String => int.TryParse(v.GetString(), out var n) ? n : null,
            _ => null,
        };
    }

    private static bool GetBool(Dictionary<string, JsonElement> args, string name)
    {
        if (!args.TryGetValue(name, out var v))
        {
            return false;
        }

        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) && b,
            _ => false,
        };
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch
        {
            // 忽略。
        }
        _cts.Dispose();
    }

    private sealed class HttpRequest
    {
        public string Method { get; init; } = "GET";
        public string Path { get; init; } = "/";
        public string? Body { get; set; }
    }
}
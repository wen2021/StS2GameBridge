using System.Text.Json;
using GameBridge;

Native.EnableDpiAwareness();

var window = new GameWindow();
var input = new InputSender(window);
var actions = new GameActions(window, input);
var jsonOpts = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    // 本地化文本是中文且含 +/ 等符号：UnsafeRelaxed 不做 HTML 安全转义，CLI 输出才可读。
    // 本程序输出给本机调用方（脚本/LLM），不直接拼进网页。
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};
var bodyJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

string command = args.Length > 0 ? args[0].ToLowerInvariant() : "serve";
int argIndex = 1;

// 全局 --input：任何命令前都生效（默认 auto）。抽掉参数后再交给各命令解析，避免被当位置参数。
{
    var kept = new List<string>(args.Length);
    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "--input" && i + 1 < args.Length)
        {
            input.Mode = ParseInputMode(args[++i]);
            continue;
        }

        kept.Add(args[i]);
    }

    if (kept.Count != args.Length)
    {
        args = kept.ToArray();
        command = args.Length > 0 ? args[0].ToLowerInvariant() : "serve";
    }
}

// CLI 模式下 stdout 只留结果 JSON（日志全落文件）；serve 模式保留控制台回显。
BridgeLog.EchoToConsole = command == "serve";
BridgeLog.Write($"[cli] {string.Join(' ', args)}");

switch (command)
{
    case "serve":
    {
        int port = 5587;
        string? pckPath = null;
        string lang = "zhs";
        while (argIndex < args.Length)
        {
            switch (args[argIndex])
            {
                case "--port":
                    port = int.Parse(args[++argIndex]);
                    break;
                case "--dry":
                    input.DryRun = true;
                    break;
                case "--pck":
                    pckPath = args[++argIndex];
                    break;
                case "--lang":
                    lang = args[++argIndex];
                    break;
            }
            argIndex++;
        }

        window.Refresh();
        var stateReader = new ClrmdStateReader(window);
        using LocStore loc = LocStore.Create(ResolvePckPath(pckPath), lang, out string? locError);
        BridgeLog.Write(loc.Available
            ? $"[loc] pck={loc.PckPath} lang={loc.Lang} 可用语种={string.Join('/', loc.Languages)}"
            : $"[loc] 不可用: {locError}");

        using var server = new BridgeServer(window, input, actions, stateReader, port, stateReader, loc);
        server.Start();
        Console.WriteLine("按 Ctrl+C 退出。");
        var exit = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            exit.Set();
        };
        exit.Wait();
        return 0;
    }

    case "inputprobe":
    {
        int? index = null;
        int wait = 250;
        while (argIndex < args.Length)
        {
            switch (args[argIndex])
            {
                case "--index":
                    if (argIndex + 1 < args.Length && int.TryParse(args[argIndex + 1], out int parsed))
                    {
                        index = parsed;
                        argIndex++;
                    }
                    break;
                case "--wait":
                    if (argIndex + 1 < args.Length && int.TryParse(args[argIndex + 1], out int ms))
                    {
                        wait = ms;
                        argIndex++;
                    }
                    break;
            }
            argIndex++;
        }

        window.Refresh();
        using var reader = new ClrmdStateReader(window);
        InputProbeResult probe = InputProbeRunner.Run(window, input, reader, index, wait);
        Console.WriteLine(JsonSerializer.Serialize(probe, jsonOpts));
        return probe.Ok ? 0 : 1;
    }

    case "status":
    {
        window.Refresh();
        Console.WriteLine($"found={window.Found} pid={window.ProcessId} hwnd={window.Handle} title={window.Title}");
        Console.WriteLine($"client=({window.ClientRect.X},{window.ClientRect.Y}) {window.ClientRect.Width}x{window.ClientRect.Height}");
        Console.WriteLine($"foreground={window.IsForeground()}");
        return window.Found ? 0 : 1;
    }

    case "capture":
    {
        string outPath = Path.Combine(AppContext.BaseDirectory, "captures", $"shot-{DateTime.Now:HHmmss-fff}.png");
        bool focus = false;
        while (argIndex < args.Length)
        {
            if (args[argIndex] == "--out" && argIndex + 1 < args.Length)
            {
                outPath = args[++argIndex];
            }
            else if (args[argIndex] == "--focus")
            {
                focus = true;
            }
            argIndex++;
        }

        if (focus)
        {
            window.Focus();
            Thread.Sleep(150);
        }

        var saved = ScreenCapture.CaptureToPng(window, outPath);
        Console.WriteLine(saved);
        return 0;
    }

    case "focus":
        window.Refresh();
        Console.WriteLine(window.Focus() ? "focused" : "focus-failed");
        return 0;

    case "key":
    {
        if (argIndex >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge key <keyName> [times]");
            return 2;
        }

        var key = args[argIndex++];
        int times = argIndex < args.Length && int.TryParse(args[argIndex], out var t) ? t : 1;
        input.PressKey(key, times);
        return 0;
    }

    case "hold":
    {
        if (argIndex + 1 >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge hold <keyName> <ms>");
            return 2;
        }

        input.HoldKey(args[argIndex], int.Parse(args[argIndex + 1]));
        return 0;
    }

    case "click":
    {
        if (argIndex + 1 >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge click <x> <y>");
            return 2;
        }

        input.Click(int.Parse(args[argIndex]), int.Parse(args[argIndex + 1]));
        return 0;
    }

    case "select":
    {
        actions.SelectCard(int.Parse(args[argIndex]));
        return 0;
    }

    case "play":
    {
        int index = int.Parse(args[argIndex]);
        int target = argIndex + 1 < args.Length ? int.Parse(args[argIndex + 1]) : 0;
        actions.PlayCard(index, target);
        return 0;
    }

    case "playat":
    {
        if (argIndex + 2 >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge playat <index> <x> <y>");
            return 2;
        }

        actions.PlayCardAt(int.Parse(args[argIndex]), int.Parse(args[argIndex + 1]), int.Parse(args[argIndex + 2]));
        return 0;
    }

    case "endturn":
        actions.EndTurn();
        return 0;

    case "state":
    {
        var reader = new ClrmdStateReader(window);
        var snap = reader.Read();
        Console.WriteLine(JsonSerializer.Serialize(snap, jsonOpts));
        return snap.Ok ? 0 : 1;
    }

    case "enemies":
    {
        var reader = new ClrmdStateReader(window);
        var snap = reader.Read();
        if (!snap.Ok)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = snap.Error ?? "state read failed" }, jsonOpts));
            return 1;
        }
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, enemies = snap.Enemies }, jsonOpts));
        return 0;
    }

    case "piles":
    {
        var reader = new ClrmdStateReader(window);
        var piles = reader.ReadPiles();
        Console.WriteLine(JsonSerializer.Serialize(piles, jsonOpts));
        return piles.Ok ? 0 : 1;
    }

    case "run":
    {
        var reader = new ClrmdStateReader(window);
        var snap = reader.ReadRun();
        Console.WriteLine(JsonSerializer.Serialize(snap, jsonOpts));
        return snap.Ok ? 0 : 1;
    }

    case "observe":
    {
        var reader = new ClrmdStateReader(window);
        var snap = ObserveView.Build(reader.ReadRun());
        Console.WriteLine(JsonSerializer.Serialize(snap, jsonOpts));
        return snap.Ok ? 0 : 1;
    }

    case "mapinfo":
    {
        var reader = new ClrmdStateReader(window);
        var map = reader.ReadMap();
        Console.WriteLine(JsonSerializer.Serialize(map, jsonOpts));
        return map.Ok ? 0 : 1;
    }

    case "heapbench":
    {
        if (argIndex >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge heapbench <类型全名> [max]");
            return 2;
        }
        int max = argIndex + 1 < args.Length ? int.Parse(args[argIndex + 1]) : 0;
        var reader = new ClrmdStateReader(window);
        // 先做一次普通读，确保已附加并建好类型缓存
        reader.ReadRun();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var hits = reader.FindInstancesForProbe(args[argIndex], max);
        sw.Stop();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            type = args[argIndex],
            count = hits.Count,
            elapsedMs = sw.ElapsedMilliseconds,
            addrs = hits.Take(10).Select(a => $"0x{a:x}").ToList(),
        }, jsonOpts));
        return 0;
    }

    case "act":
    {
        if (argIndex >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge act <id> [target] [--version N]   例: act reward:gold:0 / act map:3,6 / act play:123456 enemy:789 / act skip");
            return 2;
        }
        var reader = new ClrmdStateReader(window);
        var runActions = new RunActions(reader, input);
        var sequence = new SequencePlayer(reader, new GameActionsExecutor(actions, input, window));
        var decisions = new DecisionActions(reader, reader, runActions, sequence,
            new MapActions(reader, input), new ScreenActions(reader, input), input);

        var rest = args.Skip(argIndex).ToList();
        string? version = null;
        int versionFlag = rest.IndexOf("--version");
        if (versionFlag > 0 && versionFlag + 1 < rest.Count)
        {
            version = rest[versionFlag + 1];
            rest.RemoveRange(versionFlag, 2);
        }

        string? target = rest.Count > 1 ? rest[1] : null;
        var result = decisions.Act(rest[0], target, version);
        Console.WriteLine(JsonSerializer.Serialize(result, jsonOpts));
        return result.Ok ? 0 : 1;
    }

    case "pick-reward":
    {
        if (argIndex >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge pick-reward <index>");
            return 2;
        }
        var reader = new ClrmdStateReader(window);
        var result = new RunActions(reader, input).PickReward(int.Parse(args[argIndex]));
        Console.WriteLine(JsonSerializer.Serialize(result, jsonOpts));
        return 0;
    }

    case "skip-rewards":
    {
        var reader = new ClrmdStateReader(window);
        var result = new RunActions(reader, input).SkipRewards();
        Console.WriteLine(JsonSerializer.Serialize(result, jsonOpts));
        return 0;
    }

    case "pick-card-reward":
    {
        if (argIndex >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge pick-card-reward <index>");
            return 2;
        }
        var reader = new ClrmdStateReader(window);
        var result = new RunActions(reader, input).PickCardReward(int.Parse(args[argIndex]));
        Console.WriteLine(JsonSerializer.Serialize(result, jsonOpts));
        return 0;
    }

    case "seq":
    {
        if (argIndex >= args.Length)
        {
            Console.Error.WriteLine("用法: GameBridge seq <json文件|内联json>");
            return 2;
        }

        var raw = args[argIndex];
        string json = raw.TrimStart().StartsWith('{') ? raw : File.ReadAllText(raw);
        var req = JsonSerializer.Deserialize<SequenceRequest>(json, bodyJson)
                  ?? throw new ArgumentException("seq 请求解析为空");
        var reader = new ClrmdStateReader(window);
        var player = new SequencePlayer(reader, new GameActionsExecutor(actions, input, window));
        var result = player.Play(req);
        Console.WriteLine(JsonSerializer.Serialize(result, jsonOpts));
        return result.Ok ? 0 : 1;
    }

    case "cardtext":
    {
        var ids = new List<string>();
        var uids = new List<ulong>();
        string? lang = null;
        string? pckPath = null;
        string? varSpec = null;
        bool upgraded = false, raw = false;
        string? parseError = null;

        while (argIndex < args.Length)
        {
            switch (args[argIndex])
            {
                case "--lang":
                    lang = ++argIndex < args.Length ? args[argIndex] : null;
                    break;
                case "--pck":
                    pckPath = ++argIndex < args.Length ? args[argIndex] : null;
                    break;
                case "--vars":
                    varSpec = ++argIndex < args.Length ? args[argIndex] : null;
                    break;
                case "--uid":
                {
                    string? rawUid = ++argIndex < args.Length ? args[argIndex] : null;
                    if (rawUid is not null && CardTextService.TryParseUid(rawUid, out ulong addr))
                    {
                        uids.Add(addr);
                    }
                    else
                    {
                        parseError = "无法解析 --uid: " + rawUid;
                    }

                    break;
                }
                case "--upgraded":
                    upgraded = true;
                    break;
                case "--raw":
                    raw = true;
                    break;
                default:
                    foreach (string part in args[argIndex].Split(',',
                                 StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        ids.Add(part);
                    }

                    break;
            }

            argIndex++;
        }

        if (parseError is not null)
        {
            Console.Error.WriteLine(parseError);
            return 2;
        }

        if (ids.Count == 0 && uids.Count == 0)
        {
            Console.Error.WriteLine("用法: GameBridge cardtext <ID[,ID...]> [--uid 0xADDR] [--lang zhs] [--upgraded] [--raw] [--vars Damage:9] [--pck 路径]");
            return 2;
        }

        using LocStore loc = LocStore.Create(ResolvePckPath(pckPath), "zhs", out _);
        var reader = new ClrmdStateReader(window);
        var service = new CardTextService(loc, reader);
        var response = service.Query(new CardTextQuery
        {
            Ids = ids,
            Uids = uids,
            Lang = lang,
            Upgraded = upgraded,
            Raw = raw,
            Vars = CardTextService.ParseVarSpec(varSpec),
        });
        Console.WriteLine(JsonSerializer.Serialize(response, jsonOpts));
        return response.Ok ? 0 : 1;
    }

    case "text":
    {
        var keys = new List<string>();
        string? lang = null;
        string? table = null;
        string? pckPath = null;
        string? varSpec = null;
        bool raw = false;

        while (argIndex < args.Length)
        {
            switch (args[argIndex])
            {
                case "--lang":
                    lang = ++argIndex < args.Length ? args[argIndex] : null;
                    break;
                case "--table":
                    table = ++argIndex < args.Length ? args[argIndex] : null;
                    break;
                case "--pck":
                    pckPath = ++argIndex < args.Length ? args[argIndex] : null;
                    break;
                case "--vars":
                    varSpec = ++argIndex < args.Length ? args[argIndex] : null;
                    break;
                case "--raw":
                    raw = true;
                    break;
                default:
                    foreach (string part in args[argIndex].Split(',',
                                 StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        keys.Add(part);
                    }

                    break;
            }

            argIndex++;
        }

        if (keys.Count == 0)
        {
            Console.Error.WriteLine("用法: GameBridge text <KEY[,KEY...]> [--table cards|relics|potions|powers|events|all] [--lang zhs] [--raw] [--vars Damage:9] [--pck 路径]");
            return 2;
        }

        using LocStore loc = LocStore.Create(ResolvePckPath(pckPath), "zhs", out _);
        var reader = new ClrmdStateReader(window);
        var service = new LocTextService(loc, reader);
        var response = service.Query(new TextQuery
        {
            Keys = keys,
            Lang = lang,
            Table = table ?? "all",
            Raw = raw,
            Vars = CardTextService.ParseVarSpec(varSpec),
        });
        Console.WriteLine(JsonSerializer.Serialize(response, jsonOpts));
        return response.Ok ? 0 : 1;
    }

    default:
        Console.Error.WriteLine("命令: serve | status | capture | key | hold | click | select | play | endturn | state | enemies | piles | run | mapinfo | observe | act | cardtext | text | pick-reward | skip-rewards | pick-card-reward | seq | inputprobe");
        Console.Error.WriteLine("全局参数: --input auto|post|sendinput（默认 auto：先后台投递，某类连续未验证才回退）");
        return 2;
}

// ---- 本地化数据定位 ---------------------------------------------------------

/// <summary>
/// 定位 SlayTheSpire2.pck：显式参数 → 运行中游戏的 exe 同目录 → 本机默认 Steam 路径。
/// 找不到返回 null（LocStore 会返回 Available=false，不编造文本）。
/// </summary>
static InputMode ParseInputMode(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
{
    "" or "auto" => InputMode.Auto,
    "post" or "postmessage" or "background" => InputMode.Post,
    "sendinput" or "send" or "focus" => InputMode.SendInput,
    _ => throw new ArgumentException($"未知 --input: {text}（可用: auto|post|sendinput）"),
};

static string? ResolvePckPath(string? explicitPath)
{
    if (!string.IsNullOrWhiteSpace(explicitPath))
    {
        return explicitPath;
    }

    try
    {
        foreach (var proc in System.Diagnostics.Process.GetProcessesByName("SlayTheSpire2"))
        {
            using (proc)
            {
                try
                {
                    string? exeDir = Path.GetDirectoryName(proc.MainModule?.FileName);
                    if (exeDir is not null)
                    {
                        string candidate = Path.Combine(exeDir, "SlayTheSpire2.pck");
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                }
                catch
                {
                    // 模块路径不可读（权限/进程刚退出）：继续尝试下一个来源。
                }
            }
        }
    }
    catch
    {
        // 进程枚举失败：继续。
    }

    const string fallback = @"D:\Steam\steamapps\common\Slay the Spire 2\SlayTheSpire2.pck";
    return File.Exists(fallback) ? fallback : null;
}
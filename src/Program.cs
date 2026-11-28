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
};
var bodyJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

string command = args.Length > 0 ? args[0].ToLowerInvariant() : "serve";
int argIndex = 1;

// CLI 模式下 stdout 只留结果 JSON（日志全落文件）；serve 模式保留控制台回显。
BridgeLog.EchoToConsole = command == "serve";
BridgeLog.Write($"[cli] {string.Join(' ', args)}");

switch (command)
{
    case "serve":
    {
        int port = 5587;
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
            }
            argIndex++;
        }

        window.Refresh();
        var stateReader = new ClrmdStateReader(window);
        using var server = new BridgeServer(window, input, actions, stateReader, port, stateReader);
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
            new MapActions(reader, input), new ScreenActions(reader, input));

        var rest = args.Skip(argIndex).ToList();
        long? version = null;
        int versionFlag = rest.IndexOf("--version");
        if (versionFlag > 0 && versionFlag + 1 < rest.Count && long.TryParse(rest[versionFlag + 1], out long parsedVersion))
        {
            version = parsedVersion;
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

    default:
        Console.Error.WriteLine("命令: serve | status | capture | key | hold | click | select | play | endturn | state | enemies | piles | run | mapinfo | observe | act | pick-reward | skip-rewards | pick-card-reward | seq");
        return 2;
}
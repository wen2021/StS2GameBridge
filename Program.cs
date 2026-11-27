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
        using var server = new BridgeServer(window, input, actions, stateReader, port);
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
        Console.Error.WriteLine("命令: serve | status | capture | key | hold | click | select | play | endturn | state | enemies | seq");
        return 2;
}
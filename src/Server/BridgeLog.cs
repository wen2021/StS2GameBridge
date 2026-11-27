namespace GameBridge;

/// <summary>极简日志：控制台（可关）+ 文件。CLI 模式关掉控制台回显，避免污染 stdout 的 JSON。</summary>
public static class BridgeLog
{
    private static readonly object Sync = new();

    public static string FilePath { get; set; } = ResolvePath();

    /// <summary>默认写到程序目录；可用环境变量 GAMEBRIDGE_LOG 覆盖（便于只读环境/分目录排查）。</summary>
    private static string ResolvePath()
    {
        string? env = Environment.GetEnvironmentVariable("GAMEBRIDGE_LOG");
        return string.IsNullOrWhiteSpace(env)
            ? Path.Combine(AppContext.BaseDirectory, "gamebridge.log")
            : env;
    }

    /// <summary>true=同时打印到控制台；CLI 非 serve 命令应关掉，保证 stdout 只有结果 JSON。</summary>
    public static bool EchoToConsole { get; set; } = true;

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}";
        if (EchoToConsole)
            Console.WriteLine(line);
        try
        {
            lock (Sync)
            {
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // 日志失败不影响主流程。
        }
    }
}

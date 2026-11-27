namespace GameBridge;

/// <summary>极简日志：控制台 + 文件。</summary>
public static class BridgeLog
{
    private static readonly object Sync = new();

    public static string FilePath { get; set; } =
        Path.Combine(AppContext.BaseDirectory, "gamebridge.log");

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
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
using System.Diagnostics;

namespace GameBridge;

/// <summary>游戏窗口定位与焦点管理。</summary>
public sealed class GameWindow
{
    public const string DefaultProcessName = "SlayTheSpire2";
    public const string DefaultTitle = "Slay the Spire 2";

    public IntPtr Handle { get; private set; }
    public int ProcessId { get; private set; }
    public string Title { get; private set; } = "";
    public Rect ClientRect { get; private set; }

    public bool Found => Handle != IntPtr.Zero && Native.IsWindow(Handle);

    /// <summary>重新按进程名找窗口。</summary>
    public bool Refresh(string processName = DefaultProcessName)
    {
        if (Handle != IntPtr.Zero && Native.IsWindow(Handle))
        {
            UpdateClientRect();
            return true;
        }

        Handle = IntPtr.Zero;
        ProcessId = 0;
        ClientRect = default;

        Process[] procs;
        try
        {
            procs = Process.GetProcessesByName(processName);
        }
        catch
        {
            return false;
        }

        foreach (var p in procs)
        {
            try
            {
                if (p.MainWindowHandle == IntPtr.Zero)
                {
                    continue;
                }

                Handle = p.MainWindowHandle;
                ProcessId = p.Id;
                Title = p.MainWindowTitle;
                UpdateClientRect();
                return true;
            }
            catch
            {
                // 进程可能刚好退出，继续找下一个。
            }
        }

        return false;
    }

    public void UpdateClientRect()
    {
        if (Handle == IntPtr.Zero || !Native.GetClientRect(Handle, out var r))
        {
            ClientRect = default;
            return;
        }

        var origin = new Native.POINT { X = 0, Y = 0 };
        Native.ClientToScreen(Handle, ref origin);
        ClientRect = new Rect(origin.X, origin.Y, r.Right - r.Left, r.Bottom - r.Top);
    }

    /// <summary>把窗口拉到前台，输入才能进游戏。</summary>
    public bool Focus()
    {
        if (!Found)
        {
            return false;
        }

        if (Native.IsIconic(Handle))
        {
            Native.ShowWindow(Handle, Native.SW_RESTORE);
        }

        // Windows 会阻止后台进程抢前台：临时把输入队列挂到当前前台窗口的线程上。
        IntPtr foreground = Native.GetForegroundWindow();
        uint foregroundThread = foreground == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(foreground, out _);
        uint currentThread = Native.GetCurrentThreadId();
        bool attached = false;

        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attached = Native.AttachThreadInput(currentThread, foregroundThread, true);
            }

            Native.BringWindowToTop(Handle);
            Native.SetForegroundWindow(Handle);
        }
        finally
        {
            if (attached)
            {
                Native.AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        Thread.Sleep(80);
        return Native.GetForegroundWindow() == Handle;
    }

    public bool IsForeground() => Found && Native.GetForegroundWindow() == Handle;

    public readonly record struct Rect(int X, int Y, int Width, int Height)
    {
        public bool IsEmpty => Width <= 0 || Height <= 0;
    }
}
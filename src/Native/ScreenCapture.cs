using System.Drawing;
using System.Drawing.Imaging;

namespace GameBridge;

/// <summary>窗口截屏：按客户区从桌面抓图（对 D3D12 窗口同样有效）。</summary>
public static class ScreenCapture
{
    /// <summary>抓取客户区并保存为 PNG，返回保存路径。</summary>
    public static string CaptureToPng(GameWindow window, string filePath)
    {
        window.Refresh();
        if (!window.Found)
        {
            throw new InvalidOperationException("找不到游戏窗口");
        }

        window.UpdateClientRect();
        var rect = window.ClientRect;
        if (rect.IsEmpty)
        {
            throw new InvalidOperationException("游戏窗口客户区为空（窗口可能最小化）");
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(rect.X, rect.Y, 0, 0, new Size(rect.Width, rect.Height), CopyPixelOperation.SourceCopy);
        }

        bmp.Save(filePath, ImageFormat.Png);
        return Path.GetFullPath(filePath);
    }
}
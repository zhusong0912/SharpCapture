using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using WinFormsScreen = System.Windows.Forms.Screen;

namespace SharpCapture.Services;

/// <summary>
/// 截屏服务：多显示器虚拟坐标 + GDI+ CopyFromScreen。
/// 关键：System.Windows.Forms.Screen 用别名 WinFormsScreen，避免与同名类型冲突。
/// </summary>
public static class ScreenCaptureService
{
    /// <summary>获取所有显示器的虚拟桌面边界（WPF Rect，单位：DIP）</summary>
    public static Rect GetVirtualScreenBounds()
    {
        var bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
        return new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    /// <summary>获取所有显示器信息（用于调试/显示）</summary>
    public static List<ScreenInfo> GetAllScreens()
    {
        var result = new List<ScreenInfo>();
        var index = 0;
        foreach (var screen in WinFormsScreen.AllScreens)
        {
            result.Add(new ScreenInfo
            {
                Index = index++,
                DeviceName = screen.DeviceName,
                Bounds = new Rect(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height),
                IsPrimary = screen.Primary
            });
        }
        return result;
    }

    /// <summary>
    /// 抓取屏幕指定物理区域，返回 Bitmap。
    /// x/y 可为负（多显示器副屏在左/上方）。
    /// </summary>
    public static Bitmap CaptureRegion(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentException("截图区域宽高必须大于 0");

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(width, height), CopyPixelOperation.SourceCopy);
        return bitmap;
    }

    /// <summary>抓取整个虚拟桌面</summary>
    public static Bitmap CaptureVirtualScreen()
    {
        var b = System.Windows.Forms.SystemInformation.VirtualScreen;
        return CaptureRegion(b.X, b.Y, b.Width, b.Height);
    }

    /// <summary>
    /// Bitmap 转 WPF BitmapSource（供 UI 显示）。
    /// 注意：不能用 bitmap.GetHbitmap() —— GDI 的 HBITMAP 会带入不可靠的 alpha 通道（截屏位图 alpha 多为 0 或残值），
    /// 在 WPF 里按预乘透明度渲染时，整张图会变成半透明暗灰、甚至透出底下的桌面。
    /// 这里直接按 LockBits 拷贝像素并强制不透明（Bgr32），彻底绕开 alpha 问题。
    /// </summary>
    public static BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        var w = bitmap.Width;
        var h = bitmap.Height;
        var rect = new Rectangle(0, 0, w, h);

        Bitmap? normalized = null;
        var source = bitmap;
        if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
        {
            normalized = bitmap.Clone(rect, PixelFormat.Format32bppArgb);
            source = normalized;
        }

        try
        {
            var data = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var srcStride = data.Stride;
                var rowBytes = w * 4;
                var buffer = new byte[rowBytes * h];
                var row = new byte[rowBytes];
                for (var y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * srcStride), row, 0, rowBytes);
                    Buffer.BlockCopy(row, 0, buffer, y * rowBytes, rowBytes);
                }
                // Bgr32 无 alpha 通道，显示时一律按不透明处理
                var bmpSource = BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, buffer, rowBytes);
                bmpSource.Freeze();
                return bmpSource;
            }
            finally
            {
                source.UnlockBits(data);
            }
        }
        finally
        {
            normalized?.Dispose();
        }
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}

/// <summary>显示器信息</summary>
public class ScreenInfo
{
    public int Index { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public Rect Bounds { get; set; }
    public bool IsPrimary { get; set; }
}

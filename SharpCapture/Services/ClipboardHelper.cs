using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SharpCapture.Services;

/// <summary>剪贴板写入结果：失败时如已降级保存，FallbackPath 为保存路径</summary>
internal sealed record ClipboardWriteResult(bool Success, string? FallbackPath = null)
{
    public bool UsedFallback => !Success && FallbackPath != null;

    /// <summary>给界面用的友好提示（不暴露 Win32 错误码）</summary>
    public string FriendlyMessage => Success
        ? "已复制到剪贴板"
        : FallbackPath != null
            ? $"剪贴板被其他程序占用，已保存为文件：{FallbackPath}"
            : "剪贴板被其他程序占用，请稍后重试";
}

/// <summary>
/// 统一剪贴板写入服务：解决 0x800401D0 (CLIPBRD_E_CANT_OPEN) 剪贴板被占用问题。
///
/// 相比 WPF 的 Clipboard.SetImage / SetText：
/// 1. 直接用 Win32 OpenClipboard + CF_DIB / CF_UNICODETEXT 写入，绕开 WPF/OLE 多次抢锁；
/// 2. 拿不到锁时按 30ms 间隔重试 10 次（约 0.3 秒），覆盖绝大多数瞬时占用；
/// 3. 始终在 STA 线程执行；
/// 4. 重试仍失败时降级保存到本地目录并告知路径，不让用户白截一张图。
/// </summary>
internal static class ClipboardHelper
{
    private const int MaxAttempts = 10;
    private const int DelayMs = 30;

    /// <summary>写入文本，失败时降级保存为 txt</summary>
    public static ClipboardWriteResult SetText(string text)
    {
        return RunOnSta(() =>
        {
            var bytes = Encoding.Unicode.GetBytes(text + "\0"); // CF_UNICODETEXT 需 NUL 结尾
            if (TryWriteData(Win32Api.CF_UNICODETEXT, bytes))
                return new ClipboardWriteResult(true);

            var path = SaveFallback(text);
            return new ClipboardWriteResult(false, path);
        });
    }

    /// <summary>写入 System.Drawing.Bitmap，失败时降级保存为 PNG</summary>
    public static ClipboardWriteResult SetImage(System.Drawing.Bitmap bitmap)
    {
        return RunOnSta(() =>
        {
            var source = ScreenCaptureService.ToBitmapSource(bitmap);
            return SetImageCore(source, bitmap);
        });
    }

    /// <summary>写入 WPF BitmapSource，失败时降级保存为 PNG</summary>
    public static ClipboardWriteResult SetImage(BitmapSource source)
    {
        return RunOnSta(() => SetImageCore(source, null));
    }

    private static ClipboardWriteResult SetImageCore(BitmapSource source, System.Drawing.Bitmap? fallbackBitmap)
    {
        byte[]? dib = null;
        try
        {
            dib = ToDibBytes(source);
            if (TryWriteData(Win32Api.CF_DIB, dib))
                return new ClipboardWriteResult(true);
        }
        catch
        {
            // 转 DIB 失败时仍尝试降级保存
        }

        var path = SaveFallback(source, fallbackBitmap);
        return new ClipboardWriteResult(false, path);
    }

    /// <summary>
    /// 抢锁写入剪贴板：OpenClipboard → EmptyClipboard → SetClipboardData，失败重试。
    /// SetClipboardData 成功后 HGLOBAL 所有权归系统，不能再 GlobalFree。
    /// </summary>
    private static bool TryWriteData(uint format, byte[] data)
    {
        var hMem = Win32Api.GlobalAlloc(Win32Api.GMEM_MOVEABLE, (UIntPtr)(uint)data.Length);
        if (hMem == IntPtr.Zero) return false;

        var ownedByUs = true;
        try
        {
            var ptr = Win32Api.GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                Marshal.Copy(data, 0, ptr, data.Length);
            }
            finally
            {
                Win32Api.GlobalUnlock(hMem);
            }

            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                if (!Win32Api.OpenClipboard(IntPtr.Zero))
                {
                    if (attempt < MaxAttempts - 1) Thread.Sleep(DelayMs);
                    continue;
                }

                try
                {
                    if (!Win32Api.EmptyClipboard()) continue;
                    if (Win32Api.SetClipboardData(format, hMem) != IntPtr.Zero)
                    {
                        ownedByUs = false; // 系统接管内存
                        return true;
                    }
                }
                finally
                {
                    Win32Api.CloseClipboard();
                }

                if (attempt < MaxAttempts - 1) Thread.Sleep(DelayMs);
            }

            return false;
        }
        finally
        {
            if (ownedByUs) Win32Api.GlobalFree(hMem);
        }
    }

    /// <summary>BitmapSource → CF_DIB 字节（BMP 去掉 14 字节 BITMAPFILEHEADER）</summary>
    private static byte[] ToDibBytes(BitmapSource source)
    {
        var encoder = new BmpBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        var bmp = ms.ToArray();
        if (bmp.Length <= 14) throw new InvalidDataException("BMP 数据为空");

        var dib = new byte[bmp.Length - 14];
        Buffer.BlockCopy(bmp, 14, dib, 0, dib.Length);
        return dib;
    }

    private static string? SaveFallback(string text)
    {
        try
        {
            var path = GetFallbackPath(".txt");
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return path;
        }
        catch { return null; }
    }

    private static string? SaveFallback(BitmapSource source, System.Drawing.Bitmap? fallbackBitmap)
    {
        try
        {
            var path = GetFallbackPath(".png");
            if (fallbackBitmap != null)
            {
                fallbackBitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            else
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var fs = File.Create(path);
                encoder.Save(fs);
            }
            return path;
        }
        catch { return null; }
    }

    private static string GetFallbackPath(string extension)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SharpCapture", "ClipboardFallback");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"SharpCapture_{DateTime.Now:yyyyMMdd_HHmmss_fff}{extension}");
    }

    private static T RunOnSta<T>(Func<T> action)
    {
        var app = System.Windows.Application.Current;
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ||
            app?.Dispatcher == null || app.Dispatcher.CheckAccess())
        {
            return action();
        }
        return app.Dispatcher.Invoke(action);
    }
}

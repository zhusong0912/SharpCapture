using System.Text.RegularExpressions;

namespace SharpCapture.Services;

/// <summary>
/// 划词取词服务（借鉴 TTime，跨应用通用）：
/// 1. 保存当前剪贴板完整 IDataObject
/// 2. 释放所有修饰键（防止 Ctrl 卡住）
/// 3. 模拟 Ctrl+C
/// 4. 延时读剪贴板 = 选中文本
/// 5. 还原原剪贴板（完整多格式）
/// 6. 后处理：驼峰/下划线拆分，提升翻译质量
///
/// 注意：剪贴板 API 必须在 STA 线程调用，调用方需从 WPF Dispatcher 线程执行。
/// </summary>
public static class SelectionTextService
{
    /// <summary>
    /// 取当前选中文本。返回 null 表示取词失败或无选中。
    /// </summary>
    public static string? GetSelectedText()
    {
        // 1. 保存原剪贴板（完整 DataObject，含文本/图片/文件等所有格式）
        System.Windows.Forms.IDataObject? backup = null;
        try
        {
            if (System.Windows.Forms.Clipboard.ContainsText() ||
                System.Windows.Forms.Clipboard.ContainsImage() ||
                System.Windows.Forms.Clipboard.ContainsFileDropList())
            {
                backup = System.Windows.Forms.Clipboard.GetDataObject();
            }
        }
        catch
        {
            // 剪贴板被其他程序锁住，忽略，继续取词
        }

        var selected = string.Empty;
        try
        {
            // 2. 释放修饰键 + 3. 模拟 Ctrl+C
            Win32Api.ReleaseModifierKeys();
            System.Threading.Thread.Sleep(50);
            Win32Api.SimulateCtrlC();
            System.Threading.Thread.Sleep(120);

            // 4. 读剪贴板文本
            if (System.Windows.Forms.Clipboard.ContainsText())
                selected = System.Windows.Forms.Clipboard.GetText() ?? string.Empty;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[划词] 取词失败：{ex.Message}");
        }
        finally
        {
            // 5. 还原原剪贴板
            if (backup != null)
            {
                try
                {
                    System.Windows.Forms.Clipboard.SetDataObject(backup, true);
                }
                catch
                {
                    // 还原失败不致命，仅记录
                }
            }
        }

        if (string.IsNullOrWhiteSpace(selected))
            return null;

        return NormalizeText(selected);
    }

    /// <summary>
    /// 后处理：驼峰 userName → user name，下划线 user_name → user name，
    /// 改善翻译引擎对标识符的断句。保留原文换行。
    /// </summary>
    internal static string NormalizeText(string text)
    {
        // 下划线/连字符转空格（仅当两侧都是字母数字时，避免破坏正常词组）
        text = Regex.Replace(text, @"(?<=\w)[_-](?=\w)", " ");

        // 驼峰拆分：小写/数字 后跟大写 → 插入空格
        text = Regex.Replace(text, @"(?<=[a-z0-9])(?=[A-Z])", " ");

        // 连续空格合并（保留换行）
        text = Regex.Replace(text, @"[ \t]{2,}", " ");

        return text.Trim();
    }
}

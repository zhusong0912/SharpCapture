using System.Text.RegularExpressions;

namespace SharpCapture.Services;

/// <summary>
/// 划词取词服务（借鉴 TTime，跨应用通用）：
/// 1. 保存当前剪贴板的纯文本（只备份文本，避免全格式还原拖慢 1~2 秒）
/// 2. 释放所有修饰键（防止 Ctrl 卡住）
/// 3. 模拟 Ctrl+C
/// 4. 轮询剪贴板序号，变更即读 = 选中文本（替代固定长延时）
/// 5. 还原原剪贴板文本
/// 6. 后处理：驼峰/下划线拆分，提升翻译质量
///
/// 注意：剪贴板 API 必须在 STA 线程调用，调用方需从 WPF Dispatcher 线程执行。
/// </summary>
public static class SelectionTextService
{
    /// <summary>
    /// 取当前选中文本（异步版，避免在 UI 线程 Thread.Sleep 阻塞；剪贴板调用仍在 WPF UI 线程上下文继续）。
    /// 返回 null 表示取词失败或无选中。
    /// </summary>
    public static async Task<string?> GetSelectedTextAsync()
    {
        // 1. 只备份原剪贴板的纯文本：旧版备份完整 IDataObject 再用 SetDataObject(backup, true)
        //    同步还原，剪贴板里曾放过大图/文件/表格时会卡顿 1~2 秒
        string? backupText = null;
        var hadClipboardText = false;
        try
        {
            if (System.Windows.Forms.Clipboard.ContainsText())
            {
                backupText = System.Windows.Forms.Clipboard.GetText();
                hadClipboardText = true;
            }
        }
        catch
        {
            // 剪贴板被其他程序锁住，忽略，继续取词
        }

        var selected = string.Empty;
        try
        {
            // 2. 释放修饰键 + 3. 模拟 Ctrl+C（全异步，不阻塞 UI 线程）
            Win32Api.ReleaseModifierKeys();
            await Task.Delay(15);
            var seqBefore = Win32Api.GetClipboardSequenceNumber();
            await Win32Api.SimulateCtrlCAsync();
            await WaitClipboardChangedAsync(seqBefore);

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
            // 5. 还原原剪贴板纯文本（失败不致命）
            try
            {
                if (hadClipboardText)
                    System.Windows.Forms.Clipboard.SetText(backupText ?? string.Empty);
                else if (System.Windows.Forms.Clipboard.ContainsText())
                    System.Windows.Forms.Clipboard.Clear();
            }
            catch
            {
                // 还原失败不致命，仅记录
            }
        }

        if (string.IsNullOrWhiteSpace(selected))
            return null;

        return NormalizeText(selected);
    }

    /// <summary>
    /// 轮询剪贴板序号，一旦变化立刻返回（通常 10~30ms）；最多等 120ms 兜底。
    /// 相比固定等待 120ms，既更快又不会因目标应用响应慢而漏读。
    /// </summary>
    private static async Task WaitClipboardChangedAsync(uint seqBefore)
    {
        for (var i = 0; i < 12; i++)
        {
            if (Win32Api.GetClipboardSequenceNumber() != seqBefore) return;
            await Task.Delay(10);
        }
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

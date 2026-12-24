using System.Windows;
using SharpCapture.Models;

namespace SharpCapture.Views.Settings;

/// <summary>
/// 页面共享上下文：持有配置引用、即时落盘回调、跨页/带锚点导航、模型变更标记与窗口宿主。
/// 页面不直接 new 别的页面，跨页跳转一律走 Navigate(pageKey, anchor)。
/// </summary>
public sealed class SettingsContext
{
    public required AppConfig Config { get; init; }
    public required Window Host { get; init; }
    public required Action PersistNow { get; init; }
    public required Action<string, string?> Navigate { get; init; }
    public required Action ReloadAllPages { get; init; }
    public required Action<bool> SetModelChanged { get; init; }
    public required Action<bool> SetModelDownloadSucceeded { get; init; }

    /// <summary>标记模型/OCR 有变动并立即保存生效（触发 App 释放旧工作流）</summary>
    public void MarkModelChangedAndPersist()
    {
        SetModelChanged(true);
        PersistNow();
    }

    public void ShowHelp(string anchor) => Navigate("help", anchor);
}

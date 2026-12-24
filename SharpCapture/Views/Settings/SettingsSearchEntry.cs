namespace SharpCapture.Views.Settings;

/// <summary>全局搜索条目：定位到某页的具体设置行或帮助章节</summary>
public sealed class SettingsSearchEntry
{
    public string PageKey { get; init; } = "";
    public string Section { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string[] Keywords { get; init; } = Array.Empty<string>();
    public string? AnchorName { get; init; }

    /// <summary>匹配关键字（忽略大小写）</summary>
    public bool Matches(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return false;
        return Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || Description.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || Section.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || PageKey.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || Keywords.Any(k => k.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }
}

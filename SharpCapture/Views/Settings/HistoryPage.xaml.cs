using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SharpCapture.Models;
using SharpCapture.Services;

namespace SharpCapture.Views.Settings;

/// <summary>
/// 设置页「历史记录」（P0-1）：列出翻译 / OCR 历史，可筛选、收藏、删除、清空并查看原文与译文详情。
/// 本页不写配置：所有操作直接作用于 history.json，立即生效。
/// </summary>
public partial class HistoryPage : SettingsPageBase
{
    private readonly Geometry? _icon;
    private List<HistoryRecord> _all = new();

    public HistoryPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoClock");
        RegisterAnchor("history-list", HistoryList);
        RefreshList();
    }

    public override string Key => "history";
    public override string Title => "历史记录";
    public override string Group => "系统";
    public override Geometry? Icon => _icon;
    public override int Order => 6;

    // 历史记录不写入配置，忽略设置保存流程
    public override bool IsReadOnly => true;

    public override void Load(AppConfig config) => RefreshList();
    public override void Save(AppConfig config) { }
    public override void ResetToDefault() { }

    public override Task OnNavigatedAsync()
    {
        RefreshList();
        return Task.CompletedTask;
    }

    private string SelectedKind => (CmbKind.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

    private HistoryRecord? Selected => HistoryList.SelectedItem as HistoryRecord;

    /// <summary>按当前筛选条件重新加载并展示历史列表</summary>
    private void RefreshList()
    {
        if (HistoryList == null) return;
        _all = HistoryService.LoadAll();
        var kind = SelectedKind;
        var list = _all;
        if (kind != "all")
            list = list.Where(r => r.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)).ToList();
        if (ChkFavoritesOnly.IsChecked == true)
            list = list.Where(r => r.Favorite).ToList();
        list = list.OrderByDescending(r => r.Favorite).ThenByDescending(r => r.Time).ToList();

        HistoryList.ItemsSource = list;
        TxtCount.Text = $"共 {list.Count} 条（总 {_all.Count} 条）";
        TxtEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtEmpty.Text = _all.Count == 0
            ? "暂无历史记录：翻译或识别图片后会自动出现在这里。"
            : "当前筛选条件下没有记录。";
        ClearDetail();
    }

    private void ClearDetail()
    {
        if (TxtDetailSource == null || TxtDetailTarget == null) return;
        TxtDetailSourceLabel.Text = "原文 / 识别文字";
        TxtDetailTargetLabel.Text = "译文";
        TxtDetailSource.Text = string.Empty;
        TxtDetailTarget.Text = string.Empty;
    }

    private void CmbKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshList();
    }

    private void ChkFavoritesOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshList();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshList();

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var item = Selected;
        if (item == null)
        {
            ClearDetail();
            return;
        }
        var isOcr = item.Kind.Equals("ocr", StringComparison.OrdinalIgnoreCase);
        TxtDetailSourceLabel.Text = isOcr ? "识别文字" : "原文";
        TxtDetailTargetLabel.Text = isOcr
            ? "译文（OCR 无译文）"
            : $"译文{(_all.Count == 0 ? "" : "（" + item.Engine + "）")}";
        TxtDetailSource.Text = item.SourceText;
        TxtDetailTarget.Text = item.TargetText;
    }

    private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        var item = Selected;
        if (item == null)
        {
            ShowHint("请先在列表中选中一条记录");
            return;
        }
        HistoryService.ToggleFavorite(item.Id);
        RefreshList();
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var item = Selected;
        if (item == null)
        {
            ShowHint("请先在列表中选中一条记录");
            return;
        }
        var answer = System.Windows.MessageBox.Show(Ctx.Host,
            $"确定删除这条{(item.Kind == "ocr" ? "OCR" : "翻译")}记录吗？\n\n{item.Snippet}",
            "删除历史记录", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        HistoryService.Remove(item.Id);
        RefreshList();
    }

    private void ClearUnfavorite_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(Ctx.Host,
            "确定清空所有未收藏的历史记录吗？收藏的记录会保留。",
            "清空未收藏", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        HistoryService.Clear(keepFavorites: true);
        RefreshList();
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(Ctx.Host,
            "确定清空全部历史记录吗？包括已收藏的记录，且无法恢复。",
            "清空全部历史", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        HistoryService.Clear(keepFavorites: false);
        RefreshList();
    }

    private void ShowHint(string text)
    {
        TxtEmpty.Text = text;
        TxtEmpty.Visibility = Visibility.Visible;
    }

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "历史记录", "历史记录列表", "查看翻译与 OCR 历史，支持筛选、收藏、删除与清空", "history-list", "历史", "收藏", "记录", "OCR 历史", "翻译历史");
    }
}

using System.Windows;
using System.Windows.Input;
using SharpCapture.Services;

namespace SharpCapture.Views;

/// <summary>
/// 翻译 / OCR 历史与收藏窗口（P0-1）：列出历史记录，可收藏、删除、清空，
/// 双击或点「使用并翻译」把该条原文带回翻译窗口重译。
/// </summary>
public partial class HistoryWindow : Window
{
    /// <summary>用户选择「使用并翻译」时带出的原文</summary>
    public string? SelectedText { get; private set; }

    public HistoryWindow()
    {
        InitializeComponent();
        LoadList();
    }

    private void LoadList()
    {
        var showAll = ChkFavoritesOnly.IsChecked != true;
        var all = HistoryService.LoadAll();
        var list = showAll ? all : all.Where(r => r.Favorite).ToList();
        // 收藏优先，其余保持时间倒序
        list = list.OrderByDescending(r => r.Favorite).ThenByDescending(r => r.Time).ToList();
        HistoryList.ItemsSource = list;
        TxtCount.Text = $"共 {list.Count} 条";
        if (list.Count == 0)
            TxtHint.Text = showAll ? "暂无历史记录" : "还没有收藏的记录";
    }

    private HistoryRecord? Selected => HistoryList.SelectedItem as HistoryRecord;

    private void ChkFavoritesOnly_Changed(object sender, RoutedEventArgs e) => LoadList();

    private void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => UseSelected();

    private void UseButton_Click(object sender, RoutedEventArgs e) => UseSelected();

    private void UseSelected()
    {
        var item = Selected;
        if (item == null)
        {
            TxtHint.Text = "请先选择一条历史记录";
            return;
        }
        SelectedText = item.SourceText;
        DialogResult = true;
    }

    private void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        var item = Selected;
        if (item == null)
        {
            TxtHint.Text = "请先选择一条历史记录";
            return;
        }
        HistoryService.ToggleFavorite(item.Id);
        LoadList();
        TxtHint.Text = "已更新收藏状态";
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var item = Selected;
        if (item == null)
        {
            TxtHint.Text = "请先选择一条历史记录";
            return;
        }
        HistoryService.Remove(item.Id);
        LoadList();
        TxtHint.Text = "已删除";
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            "确定清空历史记录吗？\n\n「是」= 清空全部（含收藏）；「否」= 只清空未收藏的记录；「取消」= 不清空。",
            "清空历史", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        HistoryService.Clear(keepFavorites: answer == MessageBoxResult.No);
        LoadList();
        TxtHint.Text = answer == MessageBoxResult.No ? "已清空（保留收藏）" : "已清空全部历史";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}

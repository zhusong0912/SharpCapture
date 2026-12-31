using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using SharpCapture.Models;
using SharpCapture.Services;
using SharpCapture.Views.Settings;

namespace SharpCapture.Views;

/// <summary>
/// 设置窗口外壳（Shell）：只负责分组侧栏、全局搜索、页面注册与切换、底部保存栏与关闭统一保存。
/// 具体配置项由 Views/Settings/ 下各独立页面实现，新增页面只需向 PageRegistry 加一行。
/// 保留原有构造签名、ModelDownloadSucceeded / ModelChanged 属性及自动下载 / 自动检查更新流程。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly AppConfig _config;
    private readonly Action? _onSaved;
    private readonly bool _autoDownload;
    private readonly bool _openAboutPage;
    private readonly bool _autoCheckUpdate;

    private readonly Dictionary<string, ISettingsPage> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, System.Windows.Controls.Button> _navButtons = new(StringComparer.OrdinalIgnoreCase);
    private ISettingsPage? _currentPage;
    private bool _closingHandled;

    private static readonly SolidColorBrush Accent = new(Color.FromRgb(0x0A, 0x84, 0xFF));
    private static readonly SolidColorBrush AccentDark = new(Color.FromRgb(0x0A, 0x6F, 0xE8));
    private static readonly SolidColorBrush SelectedNavBg = new(Color.FromRgb(0xE3, 0xEF, 0xFF));
    private static readonly SolidColorBrush NavText = new(Color.FromRgb(0x3A, 0x3F, 0x47));

    private static readonly (string Group, string Key, string Title, Func<ISettingsPage> Factory)[] PageRegistry =
    {
        ("基础", "general", "常规", () => new GeneralPage()),
        ("基础", "hotkeys", "热键", () => new HotkeysPage()),
        ("翻译", "translate", "翻译（语言与朗读）", () => new TranslatePage()),
        ("翻译", "engines", "翻译引擎", () => new EnginesPage()),
        ("翻译", "local-model", "本地模型", () => new LocalModelPage()),
        ("文字识别", "ocr", "文字识别（OCR）", () => new OcrPage()),
        ("系统", "history", "历史记录", () => new HistoryPage()),
        ("系统", "advanced", "高级与诊断", () => new AdvancedPage()),
        ("系统", "help", "帮助与使用说明", () => new HelpPage()),
        ("系统", "about", "关于与更新", () => new AboutPage()),
    };

    /// <summary>本窗口内是否曾成功下载模型（供 App 判断后续翻译是否继续）</summary>
    public bool ModelDownloadSucceeded { get; private set; }

    /// <summary>本窗口内是否切换/替换过模型或识别语言（供 App 释放旧的翻译工作流）</summary>
    public bool ModelChanged { get; private set; }

    public SettingsWindow(
        AppConfig config,
        Action? onSaved = null,
        bool openModelPage = false,
        bool autoDownload = false,
        bool openAboutPage = false,
        bool autoCheckUpdate = false,
        string? openPageKey = null,
        string? openAnchor = null)
    {
        // 字段必须在 InitializeComponent 之前赋值，防止 XAML 初始化事件访问空字段
        _config = config;
        _onSaved = onSaved;
        _autoDownload = autoDownload;
        _openAboutPage = openAboutPage;
        _autoCheckUpdate = autoCheckUpdate;

        var ctx = new SettingsContext
        {
            Config = _config,
            Host = this,
            PersistNow = PersistNow,
            Navigate = (pageKey, anchor) => SwitchPage(pageKey, anchor),
            ReloadAllPages = ReloadAllPages,
            SetModelChanged = v => ModelChanged = v,
            SetModelDownloadSucceeded = v => ModelDownloadSucceeded = v
        };
        Ctx = ctx;

        InitializeComponent();
        TxtNavVersion.Text = $"版本 {AppInfo.VersionText}";
        BuildNavigation();

        // 参数映射兼容：openAboutPage → about；openModelPage → local-model；openPageKey 优先
        var startKey = openPageKey
            ?? (openAboutPage ? "about" : openModelPage ? "local-model" : "general");
        SwitchPage(startKey, openAnchor);

        Loaded += async (_, _) =>
        {
            try
            {
                if (openModelPage && GetOrCreatePage("local-model") is LocalModelPage lm)
                    lm.RefreshModelStatus();

                if (_autoDownload)
                {
                    await AutoDownloadMissingAsync();
                }
                else if (_openAboutPage && _autoCheckUpdate && GetOrCreatePage("about") is AboutPage about)
                {
                    await about.CheckForUpdatesAsync();
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, "初始化设置页时出错：" + ex.Message, "锐截 SharpCapture",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };

        Closed += (_, _) =>
        {
            foreach (var p in _pages.Values)
            {
                try { p.CancelRunningTasks(); } catch { /* ignore */ }
            }
        };
    }

    private readonly SettingsContext Ctx;

    private static string NormalizePageKey(string key) => key switch
    {
        "model" => "local-model",
        "hotkey" => "hotkeys",
        _ => key
    };

    private static readonly Lazy<ResourceDictionary> ShellIcons = new(() => new ResourceDictionary
    {
        Source = new Uri("pack://application:,,,/SharpCapture;component/Views/IconButton.xaml", UriKind.Absolute)
    });

    private static Geometry? LoadIco(string key)
    {
        try { return ShellIcons.Value[key] as Geometry; }
        catch { return null; }
    }

    private static Geometry? NavIconFor(string pageKey) => pageKey switch
    {
        "general" => LoadIco("IcoGear"),
        "hotkeys" => LoadIco("IcoKeyboard"),
        "translate" => LoadIco("IcoTranslate"),
        "engines" => LoadIco("IcoRect"),
        "local-model" => LoadIco("IcoCube"),
        "ocr" => LoadIco("IcoOcr"),
        "advanced" => LoadIco("IcoGear"),
        "help" => LoadIco("IcoInfo"),
        "about" => LoadIco("IcoInfo"),
        _ => LoadIco("IcoGear")
    };

    // ==================== 导航与页面缓存 ====================

    private void BuildNavigation()
    {
        NavStack.Children.Clear();
        _navButtons.Clear();
        string? lastGroup = null;

        foreach (var item in PageRegistry)
        {
            if (item.Group != lastGroup)
            {
                lastGroup = item.Group;
                var header = new TextBlock
                {
                    Text = item.Group,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xA8)),
                    Margin = new Thickness(8, NavStack.Children.Count == 0 ? 0 : 12, 0, 6)
                };
                NavStack.Children.Add(header);
            }

            var btn = new System.Windows.Controls.Button
            {
                Tag = item.Key,
                Style = (Style)Resources["NavBtn"],
                ToolTip = item.Title
            };

            var path = new System.Windows.Shapes.Path
            {
                Data = NavIconFor(item.Key),
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                StrokeThickness = 1.4,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                VerticalAlignment = VerticalAlignment.Center
            };
            path.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
                new System.Windows.Data.Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(System.Windows.Controls.Button), 1) });

            var label = new TextBlock
            {
                Text = item.Title,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.SetBinding(TextBlock.ForegroundProperty,
                new System.Windows.Data.Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(System.Windows.Controls.Button), 1) });

            var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            sp.Children.Add(path);
            sp.Children.Add(label);
            btn.Content = sp;
            btn.Click += (_, _) => SwitchPage(item.Key, null);

            _navButtons[item.Key] = btn;
            NavStack.Children.Add(btn);
        }
    }

    private ISettingsPage GetOrCreatePage(string key)
    {
        key = NormalizePageKey(key);
        if (_pages.TryGetValue(key, out var existing)) return existing;

        var meta = PageRegistry.FirstOrDefault(r => r.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        var page = meta.Factory();
        page.Initialize(Ctx);
        page.Load(_config);
        _pages[key] = page;
        return page;
    }

    private void SwitchPage(string pageKey, string? anchor = null)
    {
        if (string.IsNullOrWhiteSpace(pageKey)) return;
        pageKey = NormalizePageKey(pageKey);
        if (!PageRegistry.Any(r => r.Key.Equals(pageKey, StringComparison.OrdinalIgnoreCase))) return;

        var page = GetOrCreatePage(pageKey);
        _currentPage = page;
        PageHost.Content = page.View;

        foreach (var kv in _navButtons)
        {
            var selected = kv.Key.Equals(pageKey, StringComparison.OrdinalIgnoreCase);
            var b = kv.Value;
            b.Background = selected ? SelectedNavBg : System.Windows.Media.Brushes.Transparent;
            b.Foreground = selected ? AccentDark : NavText;
            b.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            b.ApplyTemplate();
            if (b.Template.FindName("AccentBar", b) is FrameworkElement bar)
                bar.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }

        BtnResetPage.Visibility = page.IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
        TxtFooterHint.Text = page.Key.Equals("history", StringComparison.OrdinalIgnoreCase)
            ? "本页操作立即生效，不随设置保存"
            : page.IsReadOnly ? "本页为使用说明，不修改任何设置" : "更改将在关闭时自动保存并生效";

        if (!string.IsNullOrWhiteSpace(anchor))
            page.TryOpenAnchor(anchor);

        _ = SafeOnNavigatedAsync(page);
    }

    private static async Task SafeOnNavigatedAsync(ISettingsPage page)
    {
        try { await page.OnNavigatedAsync(); } catch { /* 页内已处理异常，此处兜底 */ }
    }

    private void ReloadAllPages()
    {
        foreach (var kv in _pages)
        {
            try { kv.Value.Load(_config); } catch { /* 单页重载失败不阻断其余页 */ }
        }
    }

    // ==================== 自动下载缺失模型流程（保持 App 契约） ====================

    /// <summary>自动下载缺失的 GGUF 翻译模型和/或中文 OCR 模型，全部完成后自动关闭本窗返回翻译流程。</summary>
    private async Task AutoDownloadMissingAsync()
    {
        var ok = true;
        var isLocal = (_config.TranslateEngine ?? "QwenGguf").Equals("QwenGguf", StringComparison.OrdinalIgnoreCase);

        if (isLocal && GetOrCreatePage("local-model") is LocalModelPage localPage)
        {
            localPage.RefreshModelStatus();
            if (!localPage.IsModelReady)
            {
                SwitchPage("local-model", null);
                localPage.RefreshModelStatus();
                ok = await localPage.StartDownloadAsync();
            }
        }

        if (ok && GetOrCreatePage("ocr") is OcrPage ocrPage)
        {
            ocrPage.RefreshOcrStatus();
            if (!ocrPage.IsModelReady)
            {
                SwitchPage("ocr", null);
                ocrPage.RefreshOcrStatus();
                ok = await ocrPage.StartOcrDownloadAsync();
            }
        }

        if (ok)
        {
            await Task.Delay(800);
            Close();
        }
    }

    // ==================== 全局搜索 ====================

    private sealed class SearchResultItem
    {
        public required SettingsSearchEntry Entry { get; init; }
        public string Group { get => Entry.Section; set { } }
        public string Title { get => Entry.Title; set { } }
        public string Description { get => Entry.Description; set { } }
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHint != null)
            SearchHint.Visibility = string.IsNullOrEmpty(TxtSearch.Text) ? Visibility.Visible : Visibility.Collapsed;

        if (TxtSearch == null || SearchPopup == null || SearchResultList == null || TxtSearchEmpty == null) return;
        var keyword = TxtSearch.Text?.Trim() ?? string.Empty;
        if (keyword.Length == 0)
        {
            SearchPopup.IsOpen = false;
            return;
        }

        // 汇总所有页面的搜索条目（含帮助章节），不强制切换到热键页
        var all = new List<SettingsSearchEntry>();
        foreach (var meta in PageRegistry)
        {
            try
            {
                var page = GetOrCreatePage(meta.Key);
                all.AddRange(page.GetSearchEntries());
            }
            catch { /* 某页索引失败不影响其余 */ }
        }

        var hits = all
            .Where(en => en.Matches(keyword) || PageTitleOf(en.PageKey).Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .Take(30)
            .Select(en => new SearchResultItem { Entry = en })
            .ToList();

        SearchResultList.ItemsSource = hits;
        TxtSearchEmpty.Visibility = hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchResultList.Visibility = hits.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SearchPopup.IsOpen = TxtSearch.IsKeyboardFocusWithin || IsVisible;
    }

    private static string PageTitleOf(string key) =>
        PageRegistry.FirstOrDefault(r => r.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Title ?? key;

    private void TxtSearch_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            TxtSearch.Clear();
            SearchPopup.IsOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Down && SearchPopup.IsOpen && SearchResultList.Items.Count > 0)
        {
            SearchResultList.SelectedIndex = 0;
            SearchResultList.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Return && SearchPopup.IsOpen && SearchResultList.Items.Count > 0)
        {
            var item = (SearchResultItem)(SearchResultList.SelectedItem ?? SearchResultList.Items[0]);
            GoSearchResult(item);
            e.Handled = true;
        }
    }

    private void SearchResultList_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Return && SearchResultList.SelectedItem is SearchResultItem item)
        {
            GoSearchResult(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            TxtSearch.Clear();
            SearchPopup.IsOpen = false;
            TxtSearch.Focus();
            e.Handled = true;
        }
    }

    private void SearchItem_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: SearchResultItem item })
        {
            GoSearchResult(item);
            e.Handled = true;
        }
    }

    private void GoSearchResult(SearchResultItem item)
    {
        SearchPopup.IsOpen = false;
        TxtSearch.Clear();
        SwitchPage(item.Entry.PageKey, item.Entry.AnchorName);
    }

    // ==================== 底部栏与统一保存 ====================

    private void BtnResetPage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null || _currentPage.IsReadOnly) return;
        _currentPage.ResetToDefault();
        TxtFooterHint.Text = "已恢复本页默认（关闭窗口时保存生效）";
    }

    private void BtnSaveClose_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>关闭窗口（保存并关闭 / 右上角 X / Alt+F4）一律保存并触发 onSaved；校验失败则取消关闭并定位出错页。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_closingHandled)
        {
            _closingHandled = true;
            if (!TrySaveAll(out var error, out var failedPage, out var anchor))
            {
                _closingHandled = false;
                e.Cancel = true;
                base.OnClosing(e);
                if (failedPage != null) SwitchPage(failedPage.Key, anchor);
                System.Windows.MessageBox.Show(this, error ?? "请检查输入的设置项是否正确。", "设置未保存",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        base.OnClosing(e);
    }

    private bool TrySaveAll(out string? error, out ISettingsPage? failedPage, out string? anchor)
    {
        error = null;
        failedPage = null;
        anchor = null;
        try
        {
            foreach (var page in _pages.Values)
            {
                if (page.IsReadOnly) continue;
                if (!page.Validate(out error, out anchor))
                {
                    failedPage = page;
                    return false;
                }
            }

            foreach (var page in _pages.Values)
            {
                if (!page.IsReadOnly) page.Save(_config);
            }

            ConfigService.Save(_config);
            _onSaved?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            error = "保存设置失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>即时保存（引擎开关、模型变更等即时生效项调用），同步写回当前可见页控件后落盘</summary>
    private void PersistNow()
    {
        try
        {
            if (_currentPage != null && !_currentPage.IsReadOnly)
                _currentPage.Save(_config);
            ConfigService.Save(_config);
            _onSaved?.Invoke();
        }
        catch { /* 即时保存失败不弹窗，关闭时会统一重试 */ }
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (_currentPage != null && _currentPage.HandlePreviewKeyDown(e))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }
}

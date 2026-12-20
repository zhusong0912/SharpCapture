using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using SharpCapture.Models;
using SharpCapture.Services;
using SharpCapture.Services.Translation;

namespace SharpCapture.Views;

/// <summary>
/// 设置窗口：常规 / 热键 / 翻译模型三页（左侧图标导航 + 功能搜索 + 分组卡片）。
/// 直接修改传入的 AppConfig 引用，保存时落盘并回调通知 App 即时生效。
/// 模型页内嵌下载进度，首次翻译无模型时由 App 打开此窗口并自动下载。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly AppConfig _config;
    private readonly Action? _onSaved;
    private readonly bool _autoDownload;
    private ModelDownloadService? _downloader;
    private CancellationTokenSource? _cts;
    private readonly OcrModelDownloadService _ocrDownloader = new();
    private CancellationTokenSource? _ocrCts;
    private bool _ready; // 控件初始化完成前忽略 ValueChanged（XAML 加载时 Minimum 会强制调整 Value 触发假事件）

    // 关于与更新
    private UpdateInfo? _latestUpdate;
    private CancellationTokenSource? _updateCts;
    private bool _checkingUpdate;
    private bool _updateCheckedOnce;
    private bool _downloadingUpdate;

    // 热键捕获状态
    private HotkeyConfig? _capturing;
    private HotkeyItem? _capturingItem;
    private string _capturePrevDisplay = "未设置";
    private readonly List<HotkeyItem> _allHotkeyItems = new();
    private string _hotkeyCategory = "全部";

    /// <summary>本窗口内是否曾成功下载模型（供 App 判断后续翻译是否继续）</summary>
    public bool ModelDownloadSucceeded { get; private set; }

    /// <summary>本窗口内是否切换/替换过模型（供 App 释放旧的翻译引擎，下次翻译用新模型重新加载）</summary>
    public bool ModelChanged { get; private set; }

    /// <summary>
    /// 构造：config 为内存中的配置引用；onSaved 在保存后调用（App 用它重新注册热键）。
    /// openModelPage=true 时打开即定位到翻译模型页并自动开始下载。
    /// </summary>
    public SettingsWindow(
        AppConfig config,
        Action? onSaved = null,
        bool openModelPage = false,
        bool autoDownload = false,
        bool openAboutPage = false,
        bool autoCheckUpdate = false)
    {
        // 字段必须在 InitializeComponent 之前赋值：XAML 加载时 Slider 的 Minimum 会触发 ValueChanged，
        // 处理函数会访问 _config；若此时为 null 会抛 NullReferenceException（窗口直接创建失败）。
        _config = config;
        _onSaved = onSaved;
        _autoDownload = autoDownload;

        InitializeComponent();
        LoadGeneral();
        LoadHotkeys();
        LoadEngineSettings();
        InitAboutPage();
        SwitchPage(openAboutPage ? "about" : openModelPage ? "model" : "general");
        _ready = true;

        Loaded += async (_, _) =>
        {
            RefreshOcrStatus();
            if (openModelPage)
            {
                RefreshModelStatus();
                RefreshOcrStatus();
                if (_autoDownload)
                {
                    TxtDownloadStatus.Text = "准备下载，请稍候…";
                    await AutoDownloadMissingAsync();
                }
            }
            if (openAboutPage && autoCheckUpdate)
                await CheckForUpdatesAsync();
        };

        Closed += (_, _) =>
        {
            try { _updateCts?.Cancel(); } catch { /* ignore */ }
        };
    }

    // ==================== 导航 ====================

    private static readonly SolidColorBrush Accent = new(Color.FromRgb(0x0A, 0x84, 0xFF));
    private static readonly SolidColorBrush AccentDark = new(Color.FromRgb(0x0A, 0x6F, 0xE8));
    private static readonly SolidColorBrush SelectedNavBg = new(Color.FromRgb(0xE0, 0xED, 0xFF));
    private static readonly SolidColorBrush NavText = new(Color.FromRgb(0x3A, 0x3F, 0x47));
    private static readonly SolidColorBrush MutedText = new(Color.FromRgb(0x6B, 0x72, 0x7C));

    private void SwitchPage(string pageKey)
    {
        if (NavGeneral == null) return;

        void Apply(System.Windows.Controls.Button b, bool selected)
        {
            b.Background = selected ? SelectedNavBg : System.Windows.Media.Brushes.Transparent;
            b.Foreground = selected ? AccentDark : NavText;
            b.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }

        Apply(NavGeneral, pageKey == "general");
        Apply(NavHotkey, pageKey == "hotkey");
        Apply(NavModel, pageKey == "model");
        Apply(NavAbout, pageKey == "about");

        PageGeneral.Visibility = pageKey == "general" ? Visibility.Visible : Visibility.Collapsed;
        PageHotkey.Visibility = pageKey == "hotkey" ? Visibility.Visible : Visibility.Collapsed;
        PageModel.Visibility = pageKey == "model" ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = pageKey == "about" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NavGeneral_Click(object sender, RoutedEventArgs e) => SwitchPage("general");
    private void NavHotkey_Click(object sender, RoutedEventArgs e) => SwitchPage("hotkey");
    private void NavModel_Click(object sender, RoutedEventArgs e)
    {
        SwitchPage("model");
        RefreshModelStatus();
        RefreshOcrStatus();
    }

    private async void NavAbout_Click(object sender, RoutedEventArgs e)
    {
        SwitchPage("about");
        if (!_updateCheckedOnce && !_checkingUpdate && !_downloadingUpdate)
            await CheckForUpdatesAsync();
    }

    // ==================== 常规页 ====================

    private void LoadGeneral()
    {
        ChkTray.IsChecked = _config.ShowTrayIcon;
        // 开机自启以注册表实际状态为准（用户可能在任务管理器里禁用过启动项），并同步回配置
        var autoStart = AutoStartService.IsEnabled();
        _config.AutoStart = autoStart;
        ChkAutoStart.IsChecked = autoStart;
        ChkTranslateTopmost.IsChecked = _config.TranslateWindowTopmost;
        SldOpacity.Value = _config.PinOpacity;
        TxtOpacityValue.Text = $"{Math.Round(_config.PinOpacity * 100)}%";

        // 翻译语言与朗读
        CmbSourceLanguage.ItemsSource = LanguageCatalog.SourceOptions;
        CmbTargetLanguage.ItemsSource = LanguageCatalog.TargetOptions;
        CmbSourceLanguage.SelectedValue = LanguageCatalog.Get(_config.SourceLanguage).Code;
        var target = LanguageCatalog.Get(_config.TargetLanguage).Code;
        if (LanguageCatalog.IsAuto(target)) target = "zh-CN";
        CmbTargetLanguage.SelectedValue = target;
        SldSpeechRate.Value = Math.Clamp(_config.SpeechRate, -10, 10);
        UpdateSpeechRateText(_config.SpeechRate);

        TxtConfigPath.Text = ConfigService.GetConfigPath();
    }

    private void SldSpeechRate_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        var rate = (int)Math.Round(e.NewValue);
        _config.SpeechRate = rate;
        UpdateSpeechRateText(rate);
    }

    private void UpdateSpeechRateText(int rate)
    {
        if (TxtSpeechRateValue == null) return;
        TxtSpeechRateValue.Text = rate == 0 ? "正常"
            : rate > 0 ? $"快 +{rate}" : $"慢 {rate}";
    }

    private void SldOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return; // 控件初始化期间的假事件（XAML 设置 Minimum 时触发），忽略
        _config.PinOpacity = Math.Round(e.NewValue, 2);
        if (TxtOpacityValue != null)
            TxtOpacityValue.Text = $"{Math.Round(e.NewValue * 100)}%";
    }

    // ==================== 热键页 ====================

    private static readonly (string Action, string Name, string Desc, string Category, string Icon)[] HotkeyMeta =
    {
        ("Screenshot",          "截图",            "框选后进入标注工具栏（贴图 / 复制 / 保存）", "截图", "IcoRect"),
        ("DelayScreenshot",     "延时 3 秒截图",    "按热键后倒计时 3 秒再开始框选，方便先摆好窗口", "截图", "IcoClock"),
        ("ScreenshotCopy",      "截图复制",        "框选后直接复制到剪贴板，不进入标注工具栏", "截图", "IcoCopy"),
        ("ScreenshotSave",      "截图保存",        "框选后直接弹出保存对话框，保存为 PNG", "截图", "IcoSave"),
        ("ScreenshotPin",       "固定到屏幕",      "框选后直接把图片贴到屏幕上（贴图）", "截图", "IcoPin"),
        ("ScreenshotScroll",    "滚动截图",        "框选后直接进入滚动长截图（手动滚动，左键结束）", "截图", "IcoScroll"),
        ("SilentOcr",           "文本识别",        "框选区域后直接识别文字，弹出识别结果窗", "文字识别", "IcoOcr"),
        ("OcrCopy",             "文本识别后复制",  "框选区域后识别文字，并自动复制到剪贴板", "文字识别", "IcoOcr"),
        ("ScreenshotTranslate", "文本翻译",        "框选区域后直接 OCR → 翻译（不进入标注页）", "翻译", "IcoTranslate"),
        ("ChoiceTranslate",     "划词翻译",        "取选中文字 → 翻译", "翻译", "IcoTranslate"),
        ("InputTranslate",      "输入翻译",        "弹窗输入文字 → 翻译", "翻译", "IcoText"),
    };

    private sealed class HotkeyItem : INotifyPropertyChanged
    {
        public string Action { get; set; } = "";
        public string Name { get; set; } = "";
        public string Desc { get; set; } = "";
        public string Category { get; set; } = "";
        public Geometry? Icon { get; set; }

        private string _display = "未设置";
        public string Display
        {
            get => _display;
            set
            {
                if (_display == value) return;
                _display = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Display)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSet)));
            }
        }

        /// <summary>是否已绑定热键（用于右侧胶囊按钮变绿）</summary>
        public bool IsSet => !string.IsNullOrWhiteSpace(_display) && _display != "未设置" && _display != "请按组合键…";

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private void LoadHotkeys()
    {
        _allHotkeyItems.Clear();
        foreach (var meta in HotkeyMeta)
        {
            var cfg = _config.Hotkeys.FirstOrDefault(h => h.Action == meta.Action);
            var display = cfg?.Display;
            _allHotkeyItems.Add(new HotkeyItem
            {
                Action = meta.Action,
                Name = meta.Name,
                Desc = meta.Desc,
                Category = meta.Category,
                Icon = TryFindResource(meta.Icon) as Geometry,
                Display = string.IsNullOrWhiteSpace(display) ? "未设置" : display
            });
        }
        SelectTab(_hotkeyCategory);
        ApplyHotkeyFilter();
    }

    private void SelectTab(string category)
    {
        _hotkeyCategory = category;
        if (TabAll == null) return;

        void Apply(System.Windows.Controls.Button b)
        {
            var selected = (b.Tag as string) == category;
            b.Background = selected ? new SolidColorBrush(Color.FromRgb(0xE3, 0xEF, 0xFF)) : System.Windows.Media.Brushes.Transparent;
            b.Foreground = selected ? AccentDark : MutedText;
            b.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }

        Apply(TabAll);
        Apply(TabShot);
        Apply(TabOcr);
        Apply(TabTrans);
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(((FrameworkElement)sender).Tag as string ?? "全部");
        ApplyHotkeyFilter();
    }

    private void TxtSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (SearchHint != null)
            SearchHint.Visibility = string.IsNullOrEmpty(TxtSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (NavGeneral == null) return;

        if (TxtSearch.Text.Trim().Length > 0)
        {
            // 输入搜索词时自动切到热键页，并显示全部类别中的匹配项
            if (_hotkeyCategory != "全部") SelectTab("全部");
            SwitchPage("hotkey");
        }
        ApplyHotkeyFilter();
    }

    private void ApplyHotkeyFilter()
    {
        if (HotkeyList == null) return;
        var keyword = TxtSearch?.Text?.Trim() ?? string.Empty;
        IEnumerable<HotkeyItem> src = _allHotkeyItems;
        if (_hotkeyCategory != "全部")
            src = src.Where(i => i.Category == _hotkeyCategory);
        if (keyword.Length > 0)
            src = src.Where(i => i.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                              || i.Desc.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                              || i.Display.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        var list = src.ToList();
        HotkeyList.ItemsSource = list;
        if (TxtHotkeyFilterHint != null)
            TxtHotkeyFilterHint.Text = keyword.Length > 0 ? $"搜索「{keyword}」：{list.Count} 项" : $"共 {list.Count} 项";
    }

    private void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        // 结束上一次捕获
        if (_capturingItem != null) CancelCapture();

        var btn = (System.Windows.Controls.Button)sender;
        var item = btn.DataContext as HotkeyItem;
        if (item == null) return;

        var cfg = _config.Hotkeys.FirstOrDefault(h => h.Action == item.Action);
        if (cfg == null)
        {
            cfg = new HotkeyConfig(item.Action, 0, 0, "未设置");
            _config.Hotkeys.Add(cfg);
        }
        _capturing = cfg;
        _capturingItem = item;
        _capturePrevDisplay = item.Display;
        item.Display = "请按组合键…";
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (_capturing != null)
        {
            e.Handled = true;
            if (e.Key == Key.Escape)
            {
                CancelCapture();
                return;
            }

            // WPF 中按住 Alt 时 Key 恒为 Key.System，真正的主键在 SystemKey 里。
            // 必须取 SystemKey，否则会把 "System" 当成主键存成 Key=0，热键永远注册不上。
            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            // 修饰键本身不算主键，等用户按下真正的主键
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None)
                return;

            // Backspace / Delete：清除该热键
            if (key is Key.Back or Key.Delete)
            {
                ClearCaptureHotkey();
                return;
            }

            var mods = Keyboard.Modifiers;
            // Key.System 本身就代表 Alt 被按下；某些 WPF 版本 Keyboard.Modifiers 此时不含 Alt，补上
            if (e.Key == Key.System) mods |= ModifierKeys.Alt;
            uint modifierFlags = 0;
            var parts = new List<string>();
            if ((mods & ModifierKeys.Control) != 0) { modifierFlags |= Win32Api.MOD_CONTROL; parts.Add("Ctrl"); }
            if ((mods & ModifierKeys.Alt) != 0) { modifierFlags |= Win32Api.MOD_ALT; parts.Add("Alt"); }
            if ((mods & ModifierKeys.Shift) != 0) { modifierFlags |= Win32Api.MOD_SHIFT; parts.Add("Shift"); }
            if ((mods & ModifierKeys.Windows) != 0) { modifierFlags |= Win32Api.MOD_WIN; parts.Add("Win"); }
            parts.Add(key.ToString());
            if (modifierFlags == 0)
            {
                // 纯主键（无修饰键）不允许，避免和系统快捷键冲突
                return;
            }

            _capturing.Modifiers = modifierFlags;
            _capturing.Key = (uint)KeyInterop.VirtualKeyFromKey(key);
            _capturing.Display = string.Join("+", parts);
            if (_capturingItem != null)
                _capturingItem.Display = _capturing.Display;
            _capturing = null;
            _capturingItem = null;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>捕获中按 Backspace/Delete：清除该热键</summary>
    private void ClearCaptureHotkey()
    {
        if (_capturing == null) return;
        _capturing.Modifiers = 0;
        _capturing.Key = 0;
        _capturing.Display = "未设置";
        if (_capturingItem != null) _capturingItem.Display = "未设置";
        _capturing = null;
        _capturingItem = null;
    }

    private void CancelCapture()
    {
        if (_capturingItem != null) _capturingItem.Display = _capturePrevDisplay;
        _capturing = null;
        _capturingItem = null;
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var defaults = AppConfig.CreateDefault().Hotkeys;
        var known = new HashSet<string>();
        foreach (var d in defaults)
        {
            known.Add(d.Action);
            var cfg = _config.Hotkeys.FirstOrDefault(h => h.Action == d.Action);
            if (cfg == null)
            {
                _config.Hotkeys.Add(new HotkeyConfig(d.Action, d.Modifiers, d.Key, d.Display));
                continue;
            }
            cfg.Modifiers = d.Modifiers;
            cfg.Key = d.Key;
            cfg.Display = d.Display;
        }
        foreach (var cfg in _config.Hotkeys)
        {
            if (known.Contains(cfg.Action)) continue;
            cfg.Modifiers = 0;
            cfg.Key = 0;
            cfg.Display = "未设置";
        }
        foreach (var item in _allHotkeyItems)
        {
            var cfg = _config.Hotkeys.FirstOrDefault(h => h.Action == item.Action);
            item.Display = string.IsNullOrWhiteSpace(cfg?.Display) ? "未设置" : cfg!.Display;
        }
        ApplyHotkeyFilter();
    }

    // ==================== 翻译引擎选择 ====================

    private static readonly string[] EngineIds = { "Microsoft", "Bilibili", "MyMemory", "Google", "OpenAiCompatible", "QwenGguf" };

    private static readonly Dictionary<string, string> EngineTitles = new()
    {
        ["Microsoft"] = "微软翻译（免费）",
        ["Bilibili"] = "B站翻译（免费）",
        ["MyMemory"] = "MyMemory 翻译（免费）",
        ["Google"] = "谷歌翻译（免费）",
        ["OpenAiCompatible"] = "自定义 OpenAI 接口",
        ["QwenGguf"] = "Qwen2.5 本地模型"
    };

    private static readonly Dictionary<string, string> EngineHints = new()
    {
        ["Microsoft"] = "免费、免密钥，国内可直连。使用 Edge 翻译新端点，无需下载模型；翻译内容会发送到微软服务。",
        ["Bilibili"] = "B站 Index-Translate 免费大模型翻译，免注册免密钥，国内直连，质量较好。翻译内容会发送到 B站服务。",
        ["MyMemory"] = "官方公开免费翻译 API，免密钥、国内可直连。匿名额度约 5000 字符/天，长文本自动分段翻译。",
        ["Google"] = "免费、免密钥，翻译质量较好。国内直连通常不通，默认关闭；需配置系统代理后才可用。",
        ["OpenAiCompatible"] = "兼容标准 /chat/completions 协议，可接智谱 GLM、DeepSeek、OpenAI 等。需填写地址、API Key 和模型名。",
        ["QwenGguf"] = "完全离线，翻译内容不出本机。首次使用需下载约 1.04GB 模型；纯 CPU 可跑，一段话约 2-4 秒。"
    };

    /// <summary>当前在右侧显示配置的引擎（与是否启用无关）</summary>
    private string _selectedEngineId = "QwenGguf";

    /// <summary>供保存/测试用的"当前引擎"：取当前选中项</summary>
    private string CurrentEngineId => _selectedEngineId;

    private static readonly Dictionary<string, Border> EngineRows = new();
    private static readonly Dictionary<string, System.Windows.Controls.CheckBox> EngineSwitches = new();

    private void LoadEngineSettings()
    {
        // 注册行与开关，供选中/高亮使用
        EngineRows.Clear();
        EngineSwitches.Clear();
        EngineRows["Microsoft"] = RowMicrosoft;
        EngineRows["Bilibili"] = RowBilibili;
        EngineRows["MyMemory"] = RowMyMemory;
        EngineRows["Google"] = RowGoogle;
        EngineRows["OpenAiCompatible"] = RowOpenAi;
        EngineRows["QwenGguf"] = RowQwen;
        EngineSwitches["Microsoft"] = SwMicrosoft;
        EngineSwitches["Bilibili"] = SwBilibili;
        EngineSwitches["MyMemory"] = SwMyMemory;
        EngineSwitches["Google"] = SwGoogle;
        EngineSwitches["OpenAiCompatible"] = SwOpenAi;
        EngineSwitches["QwenGguf"] = SwQwen;

        // 载入每个引擎的开关状态（未配置默认开）
        foreach (var id in EngineIds)
            EngineSwitches[id].IsChecked = _config.IsEngineEnabled(id);

        // 选中项：优先上次使用的引擎
        var id0 = _config.TranslateEngine ?? "QwenGguf";
        _selectedEngineId = EngineTitles.ContainsKey(id0) ? id0 : "Microsoft";

        var online = _config.Online ?? new OnlineTranslateConfig();
        TxtOpenAiBaseUrl.Text = online.OpenAiBaseUrl ?? string.Empty;
        TxtOpenAiApiKey.Password = online.OpenAiApiKey ?? string.Empty;
        TxtOpenAiModel.Text = online.OpenAiModel ?? string.Empty;
        ApplyEngineVisibility();
    }

    /// <summary>点击引擎行：选中它并在右侧显示其配置</summary>
    private void EngineRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border row && row.Tag is string id)
        {
            _selectedEngineId = id;
            ApplyEngineVisibility();
        }
    }

    /// <summary>点击开关：写入启用状态；至少保留一个开启的引擎</summary>
    private void EngineToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (sender is System.Windows.Controls.CheckBox sw && sw.Tag is string id)
        {
            // 实时统计当前开启的开关数量（此时 sw 的状态已是用户点击后的最新值）
            var enabledCount = EngineSwitches.Values.Count(s => s.IsChecked == true);
            if (sw.IsChecked == false && enabledCount == 0)
            {
                // 这是最后一个开启的引擎：阻止关闭
                sw.IsChecked = true;
                System.Windows.MessageBox.Show(this, "至少要保留一个开启的翻译引擎。", "锐截 SharpCapture",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _config.EngineEnabled[id] = sw.IsChecked ?? false;
            ModelChanged = true;
            SaveOnlineSettings();
            ConfigService.Save(_config);
            _onSaved?.Invoke();
        }
    }

    private void ApplyEngineVisibility()
    {
        var id = _selectedEngineId;
        TxtEngineTitle.Text = EngineTitles.TryGetValue(id, out var title) ? title : id;
        TxtEngineHint.Text = EngineHints.TryGetValue(id, out var hint) ? hint : string.Empty;
        OpenAiPanel.Visibility = id == "OpenAiCompatible" ? Visibility.Visible : Visibility.Collapsed;
        GgufCard.Visibility = id == "QwenGguf" ? Visibility.Visible : Visibility.Collapsed;
        TxtTestResult.Text = string.Empty;

        // 高亮选中行
        foreach (var kv in EngineRows)
        {
            var isSel = kv.Key == id;
            kv.Value.Background = isSel ? new SolidColorBrush(Color.FromRgb(0xFF, 0xE9, 0xF2))
                                        : System.Windows.Media.Brushes.Transparent;
            kv.Value.BorderBrush = isSel ? new SolidColorBrush(Color.FromRgb(0xFF, 0xCF, 0xE2))
                                         : System.Windows.Media.Brushes.Transparent;
        }
    }

    /// <summary>保存在线配置到 _config（关闭窗口时调用）</summary>
    private void SaveOnlineSettings()
    {
        _config.Online ??= new OnlineTranslateConfig();
        _config.Online.OpenAiBaseUrl = TxtOpenAiBaseUrl.Text.Trim();
        _config.Online.OpenAiApiKey = TxtOpenAiApiKey.Password.Trim();
        _config.Online.OpenAiModel = TxtOpenAiModel.Text.Trim();
    }

    private async void BtnTestEngine_Click(object sender, RoutedEventArgs e)
    {
        // 先把界面上的配置写入内存，才能用当前输入测试
        _config.TranslateEngine = CurrentEngineId;
        SaveOnlineSettings();
        if (ModelChanged) { /* 已在切换时置位 */ } else ModelChanged = true;

        var engineId = CurrentEngineId;
        if (engineId == "OpenAiCompatible" &&
            (string.IsNullOrWhiteSpace(_config.Online!.OpenAiBaseUrl) ||
             string.IsNullOrWhiteSpace(_config.Online.OpenAiApiKey) ||
             string.IsNullOrWhiteSpace(_config.Online.OpenAiModel)))
        {
            TxtTestResult.Text = "请先填写接口地址、API Key 和模型名";
            return;
        }

        BtnTestEngine.IsEnabled = false;
        TxtTestResult.Text = "正在测试…";
        try
        {
            var engine = TranslateEngineFactory.Create(engineId);
            if (engine == null)
            {
                TxtTestResult.Text = "未找到该引擎";
                return;
            }
            await engine.InitializeAsync();
            var result = await engine.TranslateAsync("hello", "en", "", CancellationToken.None);
            TxtTestResult.Text = "成功：" + (result.Length > 40 ? result[..40] + "…" : result);
        }
        catch (Exception ex)
        {
            TxtTestResult.Text = "失败：" + ex.Message;
        }
        finally
        {
            BtnTestEngine.IsEnabled = true;
        }
    }

    // ==================== 翻译模型页 ====================

    /// <summary>当前启用的是否为用户自备的本地模型（非在线下载的默认 Qwen 模型）</summary>
    private bool IsCustomModel() =>
        _config.Translate.ExpectedFileSize <= 0 ||
        !string.Equals(_config.Translate.GgufFileName, TranslateConfig.DefaultGgufFileName, StringComparison.OrdinalIgnoreCase);

    private void RefreshModelStatus()
    {
        _downloader = new ModelDownloadService(_config.Translate);
        TxtModelPath.Text = _downloader.ModelPath;
        if (_downloader.IsModelReady())
        {
            TxtModelStatus.Text = IsCustomModel() ? "已就绪（本地模型，可离线翻译）" : "已就绪（可离线翻译）";
            TxtModelStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x1A, 0x9A, 0x5A));
            BtnDownload.Content = IsCustomModel() ? "已安装本地模型（无需下载）" : "已安装（无需下载）";
            BtnDownload.IsEnabled = false;
            BtnDownload.ToolTip = "翻译模型已就绪。如需重新下载或更换，请先删除模型文件，或使用「选择本地模型…」。";
            ModelDownloadSucceeded = true;
        }
        else
        {
            TxtModelStatus.Text = "未下载";
            TxtModelStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xC0, 0x50, 0x1A));
            BtnDownload.Content = "下载模型（约 1.04GB）";
            BtnDownload.IsEnabled = true;
            BtnDownload.ToolTip = null;
        }
    }

    private void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        // 在线下载按钮始终对应官方默认 Qwen 模型；若当前启用的是自备本地模型，先确认并切回默认配置
        if (IsCustomModel())
        {
            var r = System.Windows.MessageBox.Show(this,
                "将下载官方默认模型 Qwen2.5-1.5B-Instruct（约 1.04GB）并替换当前启用的本地模型，是否继续？",
                "下载默认模型", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;

            _config.Translate.GgufFileName = TranslateConfig.DefaultGgufFileName;
            _config.Translate.ExpectedFileSize = TranslateConfig.DefaultFileSize;
            _config.Translate.DownloadUrlTemplate = TranslateConfig.DefaultDownloadUrlTemplate;
            ModelChanged = true;
            _downloader = new ModelDownloadService(_config.Translate);
            TxtModelPath.Text = _downloader.ModelPath;
        }
        _ = StartDownloadAsync();
    }

    /// <summary>选择网上下载好的 .gguf 模型：校验 → 复制到 Models\ → 立即启用</summary>
    private async void BtnChooseModel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择本地 GGUF 翻译模型",
            Filter = "GGUF 模型文件 (*.gguf)|*.gguf|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dlg.ShowDialog(this) != true) return;

        var src = dlg.FileName;
        if (!LocalModelInstaller.IsValidGguf(src, out var error))
        {
            System.Windows.MessageBox.Show(this, error, "无法使用该模型",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var modelsDir = ModelLocator.GetModelsDirectory();
        var destPath = Path.Combine(modelsDir, Path.GetFileName(src));
        var samePath = string.Equals(Path.GetFullPath(src), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase);
        if (!samePath && File.Exists(destPath))
        {
            var r = System.Windows.MessageBox.Show(this,
                $"Models 目录下已存在同名文件 {Path.GetFileName(src)}，是否覆盖？",
                "选择本地模型", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
        }

        BtnChoose.IsEnabled = false;
        BtnDownload.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        PbDownload.IsIndeterminate = true;
        TxtModelStatus.Text = "正在导入本地模型…";
        TxtModelStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0x6B, 0x72));
        TxtDownloadStatus.Text = "正在校验模型文件…";

        try
        {
            var progress = new Progress<string>(s => TxtDownloadStatus.Text = s);
            var installed = await Task.Run(() => LocalModelInstaller.Install(src, modelsDir, progress));

            _config.Translate.GgufFileName = Path.GetFileName(installed);
            _config.Translate.ExpectedFileSize = 0; // 用户自备模型：不按官方模型大小校验
            _config.Translate.DownloadUrlTemplate = TranslateConfig.DefaultDownloadUrlTemplate;
            ModelChanged = true;
            ModelDownloadSucceeded = true;

            PbDownload.IsIndeterminate = false;
            PbDownload.Value = 100;
            TxtDownloadStatus.Text = $"已启用本地模型：{Path.GetFileName(installed)}";
        }
        catch (Exception ex)
        {
            PbDownload.IsIndeterminate = false;
            TxtDownloadStatus.Text = "导入失败：" + ex.Message;
            System.Windows.MessageBox.Show(this, "导入模型失败：" + ex.Message, "选择本地模型",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnChoose.IsEnabled = true;
            RefreshModelStatus();
        }
    }

    private async Task<bool> StartDownloadAsync()
    {
        _downloader ??= new ModelDownloadService(_config.Translate);
        BtnDownload.IsEnabled = false;
        BtnChoose.IsEnabled = false;
        BtnCancel.Visibility = Visibility.Visible;
        ProgressPanel.Visibility = Visibility.Visible;
        PbDownload.IsIndeterminate = false;
        PbDownload.Value = 0;
        TxtDownloadStatus.Text = "正在连接镜像服务器…";
        TxtModelStatus.Text = "下载中…";
        TxtModelStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
        _cts = new CancellationTokenSource();

        var progress = new Progress<(int percent, string status)>(p =>
        {
            PbDownload.Value = p.percent;
            TxtDownloadStatus.Text = $"下载中 {p.percent}%  {p.status}";
        });

        try
        {
            await _downloader.DownloadAsync(progress, _cts.Token);
            ModelDownloadSucceeded = true;
            ModelChanged = true;
            TxtDownloadStatus.Text = "下载完成";
            RefreshModelStatus();
            return true;
        }
        catch (OperationCanceledException)
        {
            TxtDownloadStatus.Text = "已取消下载";
            TxtModelStatus.Text = "未下载";
            BtnDownload.IsEnabled = !(_downloader?.IsModelReady() ?? false);
            return false;
        }
        catch (Exception ex)
        {
            TxtDownloadStatus.Text = "下载失败：" + ex.Message;
            TxtModelStatus.Text = "下载失败";
            BtnDownload.IsEnabled = !(_downloader?.IsModelReady() ?? false);
            return false;
        }
        finally
        {
            BtnChoose.IsEnabled = true;
            BtnCancel.Visibility = Visibility.Collapsed;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
    }

    // ==================== 中文 OCR 识别模型 ====================

    private void RefreshOcrStatus()
    {
        TxtOcrPath.Text = OcrModelDownloadService.GetModelDirectory();
        if (_ocrDownloader.IsReady())
        {
            TxtOcrStatus.Text = "已安装（可识别中文）";
            TxtOcrStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x1A, 0x9A, 0x5A));
            BtnOcrDownload.Content = "已安装（无需下载）";
            BtnOcrDownload.IsEnabled = false;
            BtnOcrDownload.ToolTip = "中文 OCR 模型已安装。如需重新下载，请先删除模型文件。";
        }
        else
        {
            TxtOcrStatus.Text = "未安装（当前只能识别英文，中文截图会识别不出文字）";
            TxtOcrStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xC0, 0x50, 0x1A));
            BtnOcrDownload.Content = "下载中文 OCR 模型（约 16MB）";
            BtnOcrDownload.IsEnabled = true;
            BtnOcrDownload.ToolTip = null;
        }
    }

    private void BtnOcrDownload_Click(object sender, RoutedEventArgs e) => _ = StartOcrDownloadAsync();

    private void BtnOcrCancel_Click(object sender, RoutedEventArgs e) => _ocrCts?.Cancel();

    /// <summary>下载中文 OCR 识别模型 + 字典。返回是否成功。</summary>
    private async Task<bool> StartOcrDownloadAsync()
    {
        BtnOcrDownload.IsEnabled = false;
        BtnOcrCancel.Visibility = Visibility.Visible;
        TxtOcrStatus.Text = "下载中 0%…";
        TxtOcrStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
        _ocrCts = new CancellationTokenSource();

        var progress = new Progress<(int percent, string status)>(p =>
        {
            TxtOcrStatus.Text = $"下载中 {p.percent}%  {p.status}";
        });

        try
        {
            await _ocrDownloader.DownloadAsync(progress, _ocrCts.Token);
            ModelChanged = true; // OCR 模型已切换：释放旧引擎，下次翻译重新加载中文识别器
            RefreshOcrStatus();
            return true;
        }
        catch (OperationCanceledException)
        {
            TxtOcrStatus.Text = "已取消下载";
            TxtOcrStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xC0, 0x50, 0x1A));
            return false;
        }
        catch (Exception ex)
        {
            TxtOcrStatus.Text = "下载失败：" + ex.Message;
            TxtOcrStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xC0, 0x50, 0x1A));
            return false;
        }
        finally
        {
            // 下载成功后保持禁用（RefreshOcrStatus 已判定已安装），失败/取消时恢复可点
            BtnOcrDownload.IsEnabled = !_ocrDownloader.IsReady();
            BtnOcrCancel.Visibility = Visibility.Collapsed;
            _ocrCts?.Dispose();
            _ocrCts = null;
        }
    }

    /// <summary>首次翻译缺模型时：自动下载缺失的 GGUF 翻译模型和/或中文 OCR 模型，全部完成后自动关闭本窗返回翻译流程。</summary>
    private async Task AutoDownloadMissingAsync()
    {
        var ok = true;
        var isLocal = (_config.TranslateEngine ?? "QwenGguf")
            .Equals("QwenGguf", StringComparison.OrdinalIgnoreCase);

        // 在线引擎不需要 GGUF 翻译模型，跳过 1.04GB 下载
        if (isLocal && (!_downloader!.IsModelReady() || !ModelDownloadSucceeded))
            ok = await StartDownloadAsync();

        if (ok && !_ocrDownloader.IsReady())
            ok = await StartOcrDownloadAsync();

        if (ok)
        {
            // 短暂停留让用户看到完成，然后关闭返回翻译流程
            await Task.Delay(800);
            Close();
        }
    }

    // ==================== 关于与更新 ====================

    private void InitAboutPage()
    {
        TxtNavVersion.Text = $"版本 {AppInfo.VersionText}";
        TxtAboutVersion.Text = $"版本 {AppInfo.VersionText}";
        TxtUpdateRepo.Text = $"更新源：{AppInfo.LatestReleaseApiUrl}";

        var source = string.IsNullOrWhiteSpace(_config.UpdateDownloadSource) ? "auto" : _config.UpdateDownloadSource;
        if (source is not ("auto" or "github" or "ghproxy" or "ghfast")) source = "auto";
        CmbUpdateSource.SelectedValue = source;
    }

    private void SetUpdateStatus(string text, Color color)
    {
        TxtUpdateStatus.Text = text;
        TxtUpdateStatus.Foreground = new SolidColorBrush(color);
    }

    private void BtnOpenRepo_Click(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.RepoUrl);
    private void BtnOpenReleases_Click(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.ReleasesUrl);
    private void BtnOpenRelease_Click(object sender, RoutedEventArgs e)
    {
        var url = !string.IsNullOrWhiteSpace(_latestUpdate?.ReleaseUrl) ? _latestUpdate!.ReleaseUrl : AppInfo.ReleasesUrl;
        OpenUrl(url);
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, "打开链接失败：" + ex.Message, AppInfo.DisplayName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync();

    private async Task CheckForUpdatesAsync()
    {
        if (_checkingUpdate || _downloadingUpdate) return;
        _checkingUpdate = true;
        _updateCheckedOnce = true;
        BtnCheckUpdate.IsEnabled = false;
        UpdateNotesPanel.Visibility = Visibility.Collapsed;
        UpdateDownloadPanel.Visibility = Visibility.Collapsed;
        _latestUpdate = null;
        SetUpdateStatus("正在检查更新…", Color.FromRgb(0x6B, 0x72, 0x7C));

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        try
        {
            var result = await UpdateService.CheckForUpdatesAsync(_updateCts.Token);
            if (!result.Success)
            {
                SetUpdateStatus(result.Message, Color.FromRgb(0xC0, 0x50, 0x1A));
                return;
            }
            if (!result.HasUpdate || result.Latest == null)
            {
                SetUpdateStatus(result.Message, Color.FromRgb(0x1A, 0x9A, 0x5A));
                return;
            }

            _latestUpdate = result.Latest;
            SetUpdateStatus($"发现新版本 {_latestUpdate.VersionText}（当前 {AppInfo.VersionText}）",
                Color.FromRgb(0x0A, 0x84, 0xFF));

            TxtUpdateTitle.Text = string.IsNullOrWhiteSpace(_latestUpdate.Title)
                ? $"新版本 {_latestUpdate.VersionText}"
                : $"{_latestUpdate.Title}（{_latestUpdate.VersionText}）";
            var notes = _latestUpdate.ReleaseNotes?.Trim();
            TxtUpdateNotes.Text = string.IsNullOrWhiteSpace(notes) ? "该版本暂无更新说明。" : notes;
            BtnInstallUpdate.Visibility = _latestUpdate.HasInstaller ? Visibility.Visible : Visibility.Collapsed;
            BtnInstallUpdate.IsEnabled = true;
            if (!_latestUpdate.HasInstaller)
                SetUpdateStatus($"发现新版本 {_latestUpdate.VersionText}，未找到安装包，请打开发布页面手动下载",
                    Color.FromRgb(0xC0, 0x50, 0x1A));
            UpdateNotesPanel.Visibility = Visibility.Visible;
        }
        finally
        {
            _checkingUpdate = false;
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    private void BtnUpdateCancel_Click(object sender, RoutedEventArgs e)
    {
        try { _updateCts?.Cancel(); } catch { /* ignore */ }
    }

    private async void BtnInstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_latestUpdate == null || _downloadingUpdate) return;
        if (!_latestUpdate.HasInstaller)
        {
            BtnOpenRelease_Click(sender, e);
            return;
        }

        _downloadingUpdate = true;
        BtnCheckUpdate.IsEnabled = false;
        BtnInstallUpdate.IsEnabled = false;
        BtnOpenRelease.IsEnabled = false;
        UpdateDownloadPanel.Visibility = Visibility.Visible;
        BtnUpdateCancel.Visibility = Visibility.Visible;
        PbUpdate.IsIndeterminate = false;
        PbUpdate.Value = 0;
        TxtUpdateProgress.Text = "准备下载…";
        SetUpdateStatus($"正在下载 {_latestUpdate.VersionText} 安装包…", Color.FromRgb(0x0A, 0x84, 0xFF));

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var launching = false;
        try
        {
            var progress = new Progress<(int percent, string status)>(p =>
            {
                if (p.percent < 0)
                {
                    PbUpdate.IsIndeterminate = true;
                }
                else
                {
                    PbUpdate.IsIndeterminate = false;
                    PbUpdate.Value = Math.Clamp(p.percent, 0, 100);
                }
                TxtUpdateProgress.Text = p.status;
            });

            var info = _latestUpdate;
            var downloadSource = CmbUpdateSource.SelectedValue as string ?? _config.UpdateDownloadSource ?? "auto";
            var installerPath = await UpdateService.DownloadInstallerAsync(info, progress, _updateCts.Token, downloadSource);
            PbUpdate.IsIndeterminate = false;
            PbUpdate.Value = 100;
            TxtUpdateProgress.Text = "下载完成";
            SetUpdateStatus($"新版本 {info.VersionText} 已下载完成", Color.FromRgb(0x1A, 0x9A, 0x5A));

            var confirm = System.Windows.MessageBox.Show(this,
                $"新版本 {info.VersionText} 安装包已下载完成。\n\n点击「是」将关闭程序并启动安装，安装完成后会自动重新打开。\n点击「否」暂不安装（安装包已保存在临时目录）。",
                "安装更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                TxtUpdateProgress.Text = "安装包已保存：" + installerPath;
                return;
            }

            launching = true;
            UpdateService.RunInstaller(installerPath);
            System.Windows.Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            PbUpdate.IsIndeterminate = false;
            TxtUpdateProgress.Text = "已取消下载";
            SetUpdateStatus("已取消下载更新", Color.FromRgb(0x6B, 0x72, 0x7C));
        }
        catch (Exception ex)
        {
            PbUpdate.IsIndeterminate = false;
            TxtUpdateProgress.Text = "下载失败：" + ex.Message;
            SetUpdateStatus("下载更新失败：" + ex.Message, Color.FromRgb(0xC0, 0x50, 0x1A));
        }
        finally
        {
            _downloadingUpdate = false;
            if (!launching)
            {
                BtnCheckUpdate.IsEnabled = true;
                BtnInstallUpdate.IsEnabled = true;
                BtnOpenRelease.IsEnabled = true;
                BtnUpdateCancel.Visibility = Visibility.Collapsed;
            }
        }
    }

    // ==================== 保存 / 关闭 ====================

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        // 结束未完成的捕获
        if (_capturingItem != null) CancelCapture();

        _config.ShowTrayIcon = ChkTray.IsChecked ?? true;
        _config.TranslateWindowTopmost = ChkTranslateTopmost.IsChecked ?? false;
        _config.TranslateEngine = CurrentEngineId;
        _config.SourceLanguage = (CmbSourceLanguage.SelectedValue as string) ?? "auto";
        _config.UpdateDownloadSource = CmbUpdateSource.SelectedValue as string ?? "auto";
        var tgt = (CmbTargetLanguage.SelectedValue as string) ?? "zh-CN";
        _config.TargetLanguage = LanguageCatalog.IsAuto(tgt) ? "zh-CN" : tgt;
        SaveOnlineSettings();

        // 开机自启：写入/移除当前用户注册表 Run 项；失败时回退复选框并提示
        var wantAutoStart = ChkAutoStart.IsChecked ?? false;
        if (!AutoStartService.SetEnabled(wantAutoStart, out var autoStartError))
        {
            wantAutoStart = AutoStartService.IsEnabled();
            ChkAutoStart.IsChecked = wantAutoStart;
            System.Windows.MessageBox.Show(this, "设置开机自动启动失败：" + autoStartError, "锐截 SharpCapture",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _config.AutoStart = wantAutoStart;

        ConfigService.Save(_config);
        _onSaved?.Invoke();
        DialogResult = true;
        Close();
    }
}

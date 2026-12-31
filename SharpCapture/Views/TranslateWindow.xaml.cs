using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SharpCapture.Models;
using SharpCapture.Services;
using SharpCapture.Services.Translation;

namespace SharpCapture.Views;

/// <summary>
/// 翻译结果浮窗：原文/各引擎译文均可选中编辑、单条或全部复制、置顶开关、状态显示。
/// 译文按引擎分卡片展示，每张卡片标注引擎名与状态（翻译中/完成/失败+原因）。
/// 无边框可拖拽，不显示在任务栏。
/// 位置：首次打开居中显示，关闭时记住当前位置，下次在原位置打开。
/// 置顶：由设置「翻译窗口置顶显示」决定默认是否置顶；不置顶时点击窗口外自动关闭。
/// </summary>
public partial class TranslateWindow : Window
{
    private readonly AppConfig _config;
    private readonly ObservableCollection<TranslationCard> _cards = new();
    private bool _pinned;
    private bool _ready;
    private string _idleHint = string.Empty;
    private bool _suppressSourceChanged;
    private bool _closing; // 正在关闭/已关闭：防止失活回调在与关闭过程重叠时再次调用 Close

    /// <summary>用户点击「翻译」或在原文框按 Enter：请求用当前（可能已手动修改的）原文重新翻译</summary>
    public event Action<string>? RetranslateRequested;

    public TranslateWindow(AppConfig config)
    {
        _config = config;
        _pinned = config.TranslateWindowTopmost;

        InitializeComponent();
        ResultsItems.ItemsSource = _cards;
        Topmost = _pinned;
        ApplyPinState();
        _idleHint = _pinned ? "" : "点击窗口外自动关闭";

        InitLanguageCombos();

        ApplyInitialPlacement();
        Closing += (_, _) => { _closing = true; SpeechService.Instance.Stop(); };
        Closed += (_, _) => SavePlacement();
    }

    // ==================== 位置记忆 ====================

    /// <summary>首次居中显示；有上次位置且仍在屏幕内则沿用</summary>
    private void ApplyInitialPlacement()
    {
        var left = _config.TranslateWindowLeft;
        var top = _config.TranslateWindowTop;
        if (left.HasValue && top.HasValue && IsPositionVisible(left.Value, top.Value))
        {
            Left = left.Value;
            Top = top.Value;
            return;
        }
        CenterOnScreen();
    }

    private void CenterOnScreen()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
        Top = wa.Top + Math.Max(0, (wa.Height - Height) / 2);
    }

    /// <summary>上次位置是否仍在屏幕内（避免拔掉显示器/缩放变化后窗口跑到看不见的地方）</summary>
    private static bool IsPositionVisible(double left, double top)
    {
        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vRight = vLeft + SystemParameters.VirtualScreenWidth;
        var vBottom = vTop + SystemParameters.VirtualScreenHeight;
        return left + 80 >= vLeft && left <= vRight - 60 && top + 30 >= vTop && top <= vBottom - 40;
    }

    /// <summary>关闭时记录当前位置到配置，下次打开沿用</summary>
    private void SavePlacement()
    {
        if (double.IsNaN(Left) || double.IsNaN(Top)) return;
        _config.TranslateWindowLeft = Left;
        _config.TranslateWindowTop = Top;
        try { ConfigService.Save(_config); } catch { /* 保存失败不影响关闭 */ }
    }

    // ==================== 生命周期 ====================

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Topmost = _pinned;
        ApplyPinState();
        _idleHint = _pinned ? "" : "点击窗口外自动关闭";
        HintText.Text = _idleHint;
        Activate();
        _ready = true;
    }

    /// <summary>关闭窗口（只关闭浮窗，不退出程序；程序退出只由托盘菜单「退出」触发）</summary>
    private void CloseSafely()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); }
        catch (InvalidOperationException) { /* 已在关闭流程中，忽略 */ }
    }

    /// <summary>不置顶时，点击窗口外（窗口失活）自动关闭</summary>
    private void Window_Deactivated(object sender, System.EventArgs e)
    {
        // 关闭过程中系统会再次触发 WM_ACTIVATE → Deactivated，此时窗口正在关闭，不能再调 Close
        if (!_ready || _closing || !IsVisible) return;
        if (!Topmost) CloseSafely();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 点击文本框/按钮时不做窗口拖拽，保证文字可选可编辑
        if (IsInteractive(e.OriginalSource as DependencyObject)) return;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private static bool IsInteractive(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is System.Windows.Controls.Primitives.TextBoxBase) return true;
            if (node is System.Windows.Controls.Primitives.ButtonBase) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CloseSafely();
    }

    // ==================== 语言选择 ====================

    /// <summary>当前源语言代码（供 App 重译时使用）</summary>
    public string SourceLanguageCode =>
        SourceLangCombo.SelectedValue as string
        ?? LanguageCatalog.Get(_config.SourceLanguage).Code;

    /// <summary>当前目标语言代码</summary>
    public string TargetLanguageCode =>
        TargetLangCombo.SelectedValue as string
        ?? LanguageCatalog.Get(_config.TargetLanguage).Code;

    private void InitLanguageCombos()
    {
        SourceLangCombo.ItemsSource = LanguageCatalog.SourceOptions;
        TargetLangCombo.ItemsSource = LanguageCatalog.TargetOptions;
        SourceLangCombo.SelectedValue = LanguageCatalog.Get(_config.SourceLanguage).Code;
        var target = LanguageCatalog.Get(_config.TargetLanguage).Code;
        if (LanguageCatalog.IsAuto(target)) target = "zh-CN";
        TargetLangCombo.SelectedValue = target;
    }

    /// <summary>交换源/目标语言；「自动识别」不能作为目标，交换时回退到简体中文</summary>
    private void SwapLangButton_Click(object sender, RoutedEventArgs e)
    {
        var src = SourceLanguageCode;
        var tgt = TargetLanguageCode;
        SourceLangCombo.SelectedValue = tgt;
        TargetLangCombo.SelectedValue = LanguageCatalog.IsAuto(src) ? "zh-CN" : src;
        HintText.Text = "已交换语言，点「翻译」重译";
    }

    // ==================== 复制原文 ====================

    private void CopySourceButton_Click(object sender, RoutedEventArgs e)
    {
        var text = SourceText.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            HintText.Text = "没有可复制的原文";
            return;
        }
        CopyToClipboard(text, "原文已复制");
    }

    // ==================== 朗读 ====================

    private void SpeakSourceButton_Click(object sender, RoutedEventArgs e)
    {
        var text = SourceText.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            HintText.Text = "没有可朗读的原文";
            return;
        }
        var r = SpeechService.Instance.Speak(text, SourceLanguageCode, _config.SpeechRate);
        HintText.Text = r.Ok ? r.Message : r.Message;
    }

    private void CardSpeak_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn) return;
        if (btn.DataContext is not TranslationCard card) return;
        if (string.IsNullOrWhiteSpace(card.Text))
        {
            HintText.Text = "这条译文为空，无法朗读";
            return;
        }
        var r = SpeechService.Instance.Speak(card.Text, TargetLanguageCode, _config.SpeechRate);
        HintText.Text = r.Message;
    }

    // ==================== 内容 ====================

    /// <summary>更新状态文字（翻译中进度）</summary>
    public void SetStatus(string status) => StatusText.Text = status;

    /// <summary>按引擎信息预建卡片（全部处于"翻译中"），保证顺序稳定、结果逐条回填</summary>
    public void PrepareCards(IEnumerable<EngineInfo> engines)
    {
        NoTextNotice.Visibility = Visibility.Collapsed;
        _cards.Clear();
        _historyRecorded = false; // 新一轮翻译开始，允许再次记录历史
        foreach (var e in engines)
            _cards.Add(new TranslationCard(e.Id, e.DisplayName,
                e.Id.Equals("QwenGguf", System.StringComparison.OrdinalIgnoreCase)));
    }

    private bool _historyRecorded;

    /// <summary>记录本次翻译历史（P0-1）：由主程序在翻译完成后调用，失败忽略</summary>
    public void RecordHistory()
    {
        if (_historyRecorded) return;
        var source = SourceText.Text?.Trim();
        if (string.IsNullOrEmpty(source)) return;
        var done = _cards.Where(c => !c.IsBusy && string.IsNullOrEmpty(c.Error) && !string.IsNullOrWhiteSpace(c.Text)).ToList();
        if (done.Count == 0) return;
        var engine = string.Join(" / ", done.Select(c => c.EngineName));
        var target = done.Count == 1
            ? done[0].Text
            : string.Join(Environment.NewLine + Environment.NewLine,
                done.Select(c => $"【{c.EngineName}】{Environment.NewLine}{c.Text}"));
        try
        {
            HistoryService.Add("translate", source, target, engine, SourceLanguageCode, TargetLanguageCode);
            _historyRecorded = true;
        }
        catch { /* 历史记录失败忽略 */ }
    }

    /// <summary>打开翻译 / OCR 历史窗口，选中的原文带回原文框并重新翻译（P0-1）</summary>
    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var win = new HistoryWindow();
            if (win.ShowDialog() == true && !string.IsNullOrWhiteSpace(win.SelectedText))
            {
                _suppressSourceChanged = true;
                SourceText.Text = win.SelectedText;
                _suppressSourceChanged = false;
                TranslateButton.IsEnabled = true;
                RequestTranslate();
            }
        }
        catch (Exception ex)
        {
            HintText.Text = "打开历史失败：" + ex.Message;
        }
    }

    /// <summary>导出译文（P0-11）：Markdown / TXT / JSON</summary>
    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var source = SourceText.Text ?? string.Empty;
        var done = _cards.Where(c => !c.IsBusy && string.IsNullOrEmpty(c.Error) && !string.IsNullOrWhiteSpace(c.Text)).ToList();
        if (string.IsNullOrWhiteSpace(source) && done.Count == 0)
        {
            HintText.Text = "没有可导出的内容";
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Markdown 文件|*.md|文本文件|*.txt|JSON 文件|*.json",
            FileName = $"SharpCapture_Translate_{DateTime.Now:yyyyMMdd_HHmmss}.md"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            string content;
            if (dlg.FilterIndex == 3)
            {
                content = System.Text.Json.JsonSerializer.Serialize(new
                {
                    kind = "translate",
                    source,
                    engine = done.Count == 1 ? done[0].EngineName : "multi",
                    results = done.Select(c => new { engine = c.EngineName, text = c.Text }).ToList(),
                    exportedAt = DateTime.Now.ToString("s")
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
            else if (dlg.FilterIndex == 2)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("原文：");
                sb.AppendLine(source);
                sb.AppendLine();
                foreach (var c in done)
                {
                    sb.AppendLine($"【{c.EngineName}】");
                    sb.AppendLine(c.Text);
                    sb.AppendLine();
                }
                content = sb.ToString();
            }
            else
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("# 锐截翻译结果");
                sb.AppendLine();
                sb.AppendLine("## 原文");
                sb.AppendLine();
                sb.AppendLine(source);
                sb.AppendLine();
                sb.AppendLine("## 译文");
                foreach (var c in done)
                {
                    sb.AppendLine();
                    sb.AppendLine($"### {c.EngineName}");
                    sb.AppendLine();
                    sb.AppendLine(c.Text);
                }
                content = sb.ToString();
            }
            System.IO.File.WriteAllText(dlg.FileName, content, System.Text.Encoding.UTF8);
            HintText.Text = "已导出：" + System.IO.Path.GetFileName(dlg.FileName);
        }
        catch (Exception ex)
        {
            HintText.Text = "导出失败：" + ex.Message;
        }
    }

    /// <summary>回填单条引擎结果（由工作流逐条回调）</summary>
    public void UpdateCard(EngineTranslationItem item)
    {
        NoTextNotice.Visibility = Visibility.Collapsed;
        var card = _cards.FirstOrDefault(c => c.EngineId.Equals(item.EngineId, System.StringComparison.OrdinalIgnoreCase));
        if (card == null)
        {
            card = new TranslationCard(item.EngineId, item.EngineDisplayName, item.IsLocal);
            _cards.Add(card);
        }
        if (item.Success) card.SetSuccess(item.Text, item.Elapsed);
        else card.SetFailure(item.Error ?? "翻译失败", item.Elapsed);
    }

    /// <summary>OCR 未识别出文字：清掉停在「等待中」的引擎卡片，给出明确提示与下一步建议</summary>
    public void SetNoTextFound(string? extraHint = null)
    {
        _cards.Clear();
        NoTextNotice.Visibility = Visibility.Visible;
        NoTextExtra.Visibility = string.IsNullOrWhiteSpace(extraHint) ? Visibility.Collapsed : Visibility.Visible;
        NoTextExtra.Text = extraHint ?? string.Empty;
        StatusText.Text = "未识别到文字";
        HintText.Text = "试试框选更清晰的文字区域，或手动输入原文后点「翻译」";
        TranslateButton.IsEnabled = true;
    }

    /// <summary>只填充原文（不触发"原文已修改"提示、不动卡片），供多引擎流程使用</summary>
    public void SetSourceTextOnly(string source)
    {
        _suppressSourceChanged = true;
        SourceText.Text = source;
        _suppressSourceChanged = false;
        TranslateButton.IsEnabled = true;
    }

    /// <summary>填充原文并做收尾（兼容旧调用；结果用 UpdateCard 逐条填充）</summary>
    public void SetResult(string source, string translated, bool noTextFound)
    {
        NoTextNotice.Visibility = Visibility.Collapsed;
        _suppressSourceChanged = true;
        SourceText.Text = source;
        _suppressSourceChanged = false;

        if (_cards.Count == 0)
            _cards.Add(new TranslationCard("legacy", "翻译结果", false));
        var first = _cards[0];
        if (noTextFound)
            first.SetFailure("未识别到文字，试试框选更清晰的文字区域", System.TimeSpan.Zero);
        else
            first.SetSuccess(translated, System.TimeSpan.Zero);

        TranslateButton.IsEnabled = true;
        if (noTextFound)
        {
            StatusText.Text = "未识别到文字";
            HintText.Text = "试试框选更清晰的文字区域";
        }
        else
        {
            StatusText.Text = "翻译完成";
            HintText.Text = _idleHint;
        }
    }

    /// <summary>重新翻译进行中：禁用翻译按钮、所有卡片回到"翻译中"并显示进度</summary>
    public void SetTranslating()
    {
        NoTextNotice.Visibility = Visibility.Collapsed;
        StatusText.Text = "翻译中…";
        TranslateButton.IsEnabled = false;
        HintText.Text = "正在重新翻译…";
        foreach (var card in _cards) card.SetBusy();
    }

    /// <summary>显示一条简短提示（不改变正文）</summary>
    public void SetHint(string hint) => HintText.Text = hint;

    /// <summary>显示翻译失败的详细信息（状态栏简短，正文给出可读的错误说明）</summary>
    public void SetError(string message)
    {
        NoTextNotice.Visibility = Visibility.Collapsed;
        StatusText.Text = "翻译失败";
        if (_cards.Count == 0)
            _cards.Add(new TranslationCard("error", "翻译结果", false));
        _cards[0].SetFailure(message, System.TimeSpan.Zero);
        HintText.Text = "可关闭窗口后重试";
        TranslateButton.IsEnabled = true;
    }

    // ==================== 手动修改原文后重新翻译 ====================

    private void RequestTranslate()
    {
        if (!TranslateButton.IsEnabled) return;
        var text = SourceText.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusText.Text = "原文为空";
            HintText.Text = "请先输入要翻译的原文";
            return;
        }
        RetranslateRequested?.Invoke(text);
    }

    private void TranslateButton_Click(object sender, RoutedEventArgs e) => RequestTranslate();

    /// <summary>原文框内按 Enter 触发重新翻译；Shift+Enter 仍然换行</summary>
    private void SourceText_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            RequestTranslate();
        }
    }

    private void SourceText_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_suppressSourceChanged || !_ready) return;
        StatusText.Text = "原文已修改，点「翻译」或按 Enter 重译";
    }

    /// <summary>复制单条卡片译文</summary>
    private void CardCopy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn) return;
        if (btn.DataContext is not TranslationCard card) return;
        CopyToClipboard(card.Text, $"「{card.EngineName}」译文已复制");
    }

    /// <summary>复制全部引擎译文（每条前带引擎名）</summary>
    private void CopyAllButton_Click(object sender, RoutedEventArgs e)
    {
        var succeeded = _cards.Where(c => !c.IsBusy && string.IsNullOrEmpty(c.Error) && !string.IsNullOrWhiteSpace(c.Text)).ToList();
        if (succeeded.Count == 0)
        {
            HintText.Text = "没有可复制的译文";
            return;
        }
        var text = succeeded.Count == 1
            ? succeeded[0].Text
            : string.Join(System.Environment.NewLine + System.Environment.NewLine,
                succeeded.Select(c => $"【{c.EngineName}】{System.Environment.NewLine}{c.Text}"));
        CopyToClipboard(text, $"已复制 {succeeded.Count} 条译文");
    }

    private void CopyToClipboard(string text, string okHint)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var result = ClipboardHelper.SetText(text);
            HintText.Text = result.Success ? okHint : result.FriendlyMessage;
        }
        catch (System.Exception ex)
        {
            HintText.Text = "复制失败：" + ex.Message;
        }
    }

    private void ApplyPinState()
    {
        PinButton.Foreground = new SolidColorBrush(_pinned
            ? System.Windows.Media.Color.FromRgb(0x0A, 0x84, 0xFF)
            : System.Windows.Media.Color.FromRgb(0x77, 0x77, 0x77));
        PinButton.ToolTip = _pinned
            ? "取消置顶（恢复点击窗口外自动关闭）"
            : "置顶窗口（置顶后点击窗口外不会自动关闭）";
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _pinned = !_pinned;
        Topmost = _pinned;
        ApplyPinState();
        _idleHint = _pinned ? "" : "点击窗口外自动关闭";
        HintText.Text = _idleHint;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseSafely();
}

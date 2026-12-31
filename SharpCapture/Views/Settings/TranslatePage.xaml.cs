using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using SharpCapture.Models;
using SharpCapture.Services;

namespace SharpCapture.Views.Settings;

public partial class TranslatePage : SettingsPageBase
{
    private bool _loading;
    private readonly Geometry? _icon;
    private readonly ObservableCollection<GlossaryEntry> _glossary = new();

    public TranslatePage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoTranslate");
        RegisterAnchor("languages", CardLang);
        RegisterAnchor("speech-rate", CardSpeech);
        RegisterAnchor("glossary", CardGlossary);
        RegisterAnchor("history", CardHistory);
        GlossaryList.ItemsSource = _glossary;
    }

    public override string Key => "translate";
    public override string Title => "翻译（语言与朗读）";
    public override string Group => "翻译";
    public override Geometry? Icon => _icon;
    public override int Order => 3;

    public override void Load(AppConfig config)
    {
        _loading = true;
        CmbSourceLanguage.ItemsSource = LanguageCatalog.SourceOptions;
        CmbTargetLanguage.ItemsSource = LanguageCatalog.TargetOptions;
        CmbSourceLanguage.SelectedValue = LanguageCatalog.Get(config.SourceLanguage).Code;
        var target = LanguageCatalog.Get(config.TargetLanguage).Code;
        if (LanguageCatalog.IsAuto(target)) target = "zh-CN";
        CmbTargetLanguage.SelectedValue = target;
        SldSpeechRate.Value = Math.Clamp(config.SpeechRate, -10, 10);
        UpdateRateText((int)Math.Round(SldSpeechRate.Value));
        // 术语表（P0-2）
        _glossary.Clear();
        config.Translate ??= new TranslateConfig();
        foreach (var g in config.Translate.Glossary ?? new List<GlossaryEntry>())
        {
            if (string.IsNullOrWhiteSpace(g?.Source) || string.IsNullOrWhiteSpace(g?.Target)) continue;
            _glossary.Add(new GlossaryEntry { Source = g.Source.Trim(), Target = g.Target.Trim() });
        }
        ChkGlossaryEnabled.IsChecked = config.Translate.GlossaryEnabled;
        // 历史记录（P0-1）
        ChkSaveHistory.IsChecked = config.SaveHistory;
        TxtHistoryMaxCount.Text = Math.Clamp(config.HistoryMaxCount, 20, 5000).ToString();
        _loading = false;
    }

    public override void Save(AppConfig config)
    {
        config.SourceLanguage = CmbSourceLanguage.SelectedValue as string ?? "auto";
        var tgt = CmbTargetLanguage.SelectedValue as string ?? "zh-CN";
        config.TargetLanguage = LanguageCatalog.IsAuto(tgt) ? "zh-CN" : tgt;
        config.SpeechRate = (int)Math.Round(SldSpeechRate.Value);
        // 术语表
        config.Translate ??= new TranslateConfig();
        config.Translate.Glossary = _glossary
            .Where(g => !string.IsNullOrWhiteSpace(g.Source) && !string.IsNullOrWhiteSpace(g.Target))
            .Select(g => new GlossaryEntry { Source = g.Source.Trim(), Target = g.Target.Trim() })
            .ToList();
        config.Translate.GlossaryEnabled = ChkGlossaryEnabled.IsChecked == true;
        // 历史记录
        config.SaveHistory = ChkSaveHistory.IsChecked == true;
        if (int.TryParse(TxtHistoryMaxCount.Text.Trim(), out var max))
            config.HistoryMaxCount = Math.Clamp(max, 20, 5000);
    }

    public override void ResetToDefault()
    {
        var d = AppConfig.CreateDefault();
        _loading = true;
        CmbSourceLanguage.SelectedValue = d.SourceLanguage;
        CmbTargetLanguage.SelectedValue = d.TargetLanguage;
        SldSpeechRate.Value = d.SpeechRate;
        UpdateRateText(d.SpeechRate);
        ChkGlossaryEnabled.IsChecked = d.Translate.GlossaryEnabled;
        ChkSaveHistory.IsChecked = d.SaveHistory;
        TxtHistoryMaxCount.Text = d.HistoryMaxCount.ToString();
        _loading = false;
    }

    // ==================== 术语表（P0-2） ====================

    private void AddGlossary_Click(object sender, RoutedEventArgs e)
    {
        var s = TxtGlossarySource.Text.Trim();
        var t = TxtGlossaryTarget.Text.Trim();
        if (s.Length == 0 || t.Length == 0)
        {
            System.Windows.MessageBox.Show(Ctx.Host, "请同时填写源词和指定译法。", "术语表",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var existing = _glossary.FirstOrDefault(g => g.Source.Equals(s, StringComparison.OrdinalIgnoreCase));
        if (existing != null) existing.Target = t;
        else _glossary.Add(new GlossaryEntry { Source = s, Target = t });
        TxtGlossarySource.Text = string.Empty;
        TxtGlossaryTarget.Text = string.Empty;
        Ctx.PersistNow();
    }

    private void RemoveGlossary_Click(object sender, RoutedEventArgs e)
    {
        if (GlossaryList.SelectedItem is GlossaryEntry g)
        {
            _glossary.Remove(g);
            Ctx.PersistNow();
        }
    }

    private void ImportGlossary_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "CSV / 文本文件|*.csv;*.txt|所有文件|*.*",
            Title = "导入术语表（每行：源词,译法）"
        };
        if (dlg.ShowDialog(Ctx.Host) != true) return;
        try
        {
            var added = 0;
            foreach (var raw in File.ReadAllLines(dlg.FileName, Encoding.UTF8))
            {
                var line = raw.Trim().Trim('\uFEFF');
                if (line.Length == 0) continue;
                var sep = line.IndexOfAny(new[] { ',', '\t' });
                string s, t;
                if (sep > 0)
                {
                    s = line[..sep].Trim().Trim('"');
                    t = line[(sep + 1)..].Trim().Trim('"');
                }
                else continue;
                if (s.Length == 0 || t.Length == 0) continue;
                var existing = _glossary.FirstOrDefault(g => g.Source.Equals(s, StringComparison.OrdinalIgnoreCase));
                if (existing != null) existing.Target = t;
                else _glossary.Add(new GlossaryEntry { Source = s, Target = t });
                added++;
            }
            Ctx.PersistNow();
            System.Windows.MessageBox.Show(Ctx.Host, $"已导入 {added} 条术语。", "术语表",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(Ctx.Host, "导入失败：" + ex.Message, "术语表",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportGlossary_Click(object sender, RoutedEventArgs e)
    {
        if (_glossary.Count == 0)
        {
            System.Windows.MessageBox.Show(Ctx.Host, "当前没有可导出的术语。", "术语表",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV 文件|*.csv",
            FileName = $"SharpCapture_Glossary_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        if (dlg.ShowDialog(Ctx.Host) != true) return;
        try
        {
            var sb = new StringBuilder();
            foreach (var g in _glossary)
                sb.AppendLine($"{EscapeCsv(g.Source)},{EscapeCsv(g.Target)}");
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            System.Windows.MessageBox.Show(Ctx.Host, "已导出：" + Path.GetFileName(dlg.FileName), "术语表",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(Ctx.Host, "导出失败：" + ex.Message, "术语表",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string EscapeCsv(string s)
        => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    // ==================== 历史记录（P0-1） ====================

    private void OpenHistory_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("history", null);

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(Ctx.Host,
            "确定清空历史记录吗？\n\n「是」= 清空全部（含收藏）；「否」= 只清空未收藏的记录；「取消」= 不清空。",
            "清空历史", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        HistoryService.Clear(keepFavorites: answer == MessageBoxResult.No);
    }

    private void UpdateRateText(int rate)
    {
        if (TxtSpeechRateValue == null) return;
        TxtSpeechRateValue.Text = rate == 0 ? "正常" : rate > 0 ? $"快 +{rate}" : $"慢 {rate}";
    }

    private void SldSpeechRate_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        UpdateRateText((int)Math.Round(e.NewValue));
    }

    private void GoEngines_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("engines", null);
    private void GoLocalModel_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("local-model", null);
    private void OpenSpeechHelp_Click(object sender, RoutedEventArgs e) => Ctx.ShowHelp("translate-help");

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "语言与默认", "源语言", "原文语言，支持自动识别", "languages", "语言", "源语言", "自动识别");
        yield return Entry(Key, "语言与默认", "目标语言", "默认翻译为哪种语言", "languages", "语言", "目标语言", "语种");
        yield return Entry(Key, "朗读", "朗读语速", "调节译文与原文朗读的速度（Windows 内置语音）", "speech-rate", "朗读", "语速", "语音", "发音");
        yield return Entry(Key, "术语表", "术语表 / 自定义词典", "配置源词与指定译法（本地模型与 OpenAI 接口生效），支持导入导出 CSV", "glossary", "术语", "词典", "专有名词", "Glossary", "CSV");
        yield return Entry(Key, "历史记录", "历史记录与收藏", "保存翻译/OCR 历史、上限、回看与清空", "history", "历史", "收藏", "记录");
        yield return Entry(Key, "快捷入口", "管理翻译引擎 / 下载本地模型", "前往翻译引擎开关或本地模型下载页面", null, "引擎", "模型");
    }
}

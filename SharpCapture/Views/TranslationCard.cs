using System.ComponentModel;
using System.Windows;

namespace SharpCapture.Views;

/// <summary>
/// 翻译结果卡片：一个引擎一条，顶部显示引擎名 + 状态 + 耗时 + 复制按钮，
/// 正文为可选中/可编辑的译文；失败时正文区域显示错误原因。
/// </summary>
public sealed class TranslationCard : INotifyPropertyChanged
{
    public string EngineId { get; }
    public string EngineName { get; }
    public bool IsLocal { get; }

    /// <summary>引擎徽标文字（本地 Q / 微软 微 / 谷歌 G / 自定义 AI）</summary>
    public string Badge { get; }

    /// <summary>引擎徽标底色</summary>
    public string BadgeColor { get; }

    private string _text = string.Empty;
    public string Text
    {
        get => _text;
        set
        {
            if (_text == value) return;
            _text = value;
            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(TextVisibility));
        }
    }

    /// <summary>译文非空、非翻译中、非失败时才显示可编辑文本框</summary>
    public Visibility TextVisibility =>
        !_isBusy && string.IsNullOrEmpty(_error) && !string.IsNullOrEmpty(_text)
            ? Visibility.Visible : Visibility.Collapsed;

    private string _status = "等待中";
    public string Status
    {
        get => _status;
        set { if (_status == value) return; _status = value; OnPropertyChanged(nameof(Status)); }
    }

    private string _statusColor = "#FF9AA0A8";
    public string StatusColor
    {
        get => _statusColor;
        set { if (_statusColor == value) return; _statusColor = value; OnPropertyChanged(nameof(StatusColor)); }
    }

    private string _elapsed = string.Empty;
    public string Elapsed
    {
        get => _elapsed;
        set { if (_elapsed == value) return; _elapsed = value; OnPropertyChanged(nameof(Elapsed)); }
    }

    private string _error = string.Empty;
    public string Error
    {
        get => _error;
        set
        {
            if (_error == value) return;
            _error = value;
            OnPropertyChanged(nameof(Error));
            OnPropertyChanged(nameof(ErrorVisibility));
            OnPropertyChanged(nameof(TextVisibility));
        }
    }

    public Visibility ErrorVisibility =>
        string.IsNullOrEmpty(Error) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>正在翻译中：正文只读并显示占位提示，避免误认为空结果</summary>
    private bool _isBusy = true;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(BusyVisibility));
            OnPropertyChanged(nameof(TextVisibility));
        }
    }

    public Visibility BusyVisibility => _isBusy ? Visibility.Visible : Visibility.Collapsed;

    public TranslationCard(string engineId, string engineName, bool isLocal)
    {
        EngineId = engineId;
        EngineName = engineName;
        IsLocal = isLocal;

        (Badge, BadgeColor) = engineId switch
        {
            "QwenGguf" => ("Q", "#FF0A84FF"),
            "Microsoft" => ("微", "#FF107C10"),
            "Google" => ("G", "#FFFF8C00"),
            "OpenAiCompatible" => ("AI", "#FF7B1FA2"),
            _ => ("译", "#FF6B7280")
        };
    }

    /// <summary>进入翻译中状态</summary>
    public void SetBusy()
    {
        IsBusy = true;
        Text = string.Empty;
        Error = string.Empty;
        Elapsed = string.Empty;
        Status = "翻译中…";
        StatusColor = "#FF0A84FF";
    }

    /// <summary>翻译成功</summary>
    public void SetSuccess(string text, TimeSpan elapsed)
    {
        IsBusy = false;
        Text = text;
        Error = string.Empty;
        Elapsed = elapsed.TotalSeconds < 1 ? $"{elapsed.TotalMilliseconds:0}ms" : $"{elapsed.TotalSeconds:0.0}s";
        Status = "完成";
        StatusColor = "#FF107C10";
    }

    /// <summary>翻译失败（保留卡片显示原因）</summary>
    public void SetFailure(string reason, TimeSpan elapsed)
    {
        IsBusy = false;
        Text = string.Empty;
        Error = reason;
        Elapsed = elapsed.TotalSeconds < 1 ? $"{elapsed.TotalMilliseconds:0}ms" : $"{elapsed.TotalSeconds:0.0}s";
        Status = "失败";
        StatusColor = "#FFD32F2F";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

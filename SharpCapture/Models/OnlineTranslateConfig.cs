namespace SharpCapture.Models;

/// <summary>在线翻译引擎配置（主要是自定义 OpenAI 兼容接口）。</summary>
public sealed class OnlineTranslateConfig
{
    public string OpenAiBaseUrl { get; set; } = "";
    public string OpenAiApiKey { get; set; } = "";
    public string OpenAiModel { get; set; } = "";

    /// <summary>是否跟随系统代理（微软/谷歌在国内通常需要）</summary>
    public bool UseSystemProxy { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 30;
}

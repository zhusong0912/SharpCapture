using System.IO;

namespace SharpCapture.Models;

/// <summary>
/// 本地翻译模型配置。默认使用 Qwen2.5-1.5B-Instruct Q4_K_M（GGUF，约 1.04GB），
/// 从 hf-mirror 镜像下载；用户可在设置里导入自备模型。
/// </summary>
public sealed class TranslateConfig
{
    public const string DefaultGgufFileName = "qwen2.5-1.5b-instruct-q4_k_m.gguf";
    public const long DefaultFileSize = 1117320736;
    public const string DefaultDownloadUrlTemplate =
        "https://hf-mirror.com/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/main/{0}";

    public string GgufFileName { get; set; } = DefaultGgufFileName;
    public long ExpectedFileSize { get; set; } = DefaultFileSize;
    public string DownloadUrlTemplate { get; set; } = DefaultDownloadUrlTemplate;

    /// <summary>0 表示自动（CPU 核心数的一半，至少 2）</summary>
    public int ThreadCount { get; set; }

    /// <summary>
    /// llama.cpp 上下文长度。翻译按标点切句、单句很短，1024 已足够容纳 prompt+译文；
    /// 从 4096 降到 1024 可把 KV cache 从约 112MB 降到约 28MB。
    /// 实际加载时还会再钳制一次上限（见 QwenGgufEngine），确保老配置文件的 4096 也生效。
    /// </summary>
    public int ContextSize { get; set; } = 1024;

    /// <summary>GPU 层数；纯 CPU 环境用 0</summary>
    public int GpuLayerCount { get; set; }

    /// <summary>术语表：翻译时把 Source 按 Target 的指定译法输出（P0-2）</summary>
    public List<GlossaryEntry> Glossary { get; set; } = new();

    /// <summary>术语表总开关：关闭后不向任何引擎注入术语</summary>
    public bool GlossaryEnabled { get; set; } = true;

    /// <summary>启用的有效术语（去掉空项、大小写不敏感去重）</summary>
    public IEnumerable<GlossaryEntry> GetActiveGlossary()
    {
        if (!GlossaryEnabled || Glossary == null) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in Glossary)
        {
            if (g == null) continue;
            var s = g.Source?.Trim() ?? string.Empty;
            var t = g.Target?.Trim() ?? string.Empty;
            if (s.Length == 0 || t.Length == 0) continue;
            if (!seen.Add(s)) continue;
            yield return new GlossaryEntry { Source = s, Target = t };
        }
    }

    /// <summary>拼成提示用的术语说明（最多 50 条）；无启用术语时返回空字符串</summary>
    public string BuildGlossaryHint()
    {
        var terms = GetActiveGlossary().Take(50).Select(g => $"{g.Source}→{g.Target}").ToList();
        if (terms.Count == 0) return string.Empty;
        return " 术语表（必须严格按以下译法输出）：" + string.Join("；", terms) + "。";
    }

    /// <summary>模型完整路径：安装目录下的 Models\GgufFileName</summary>
    public string GetModelPath(string modelsDirectory) => Path.Combine(modelsDirectory, GgufFileName);
}

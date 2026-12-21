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

    /// <summary>模型完整路径：安装目录下的 Models\GgufFileName</summary>
    public string GetModelPath(string modelsDirectory) => Path.Combine(modelsDirectory, GgufFileName);
}

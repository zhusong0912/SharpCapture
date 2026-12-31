using System.IO;
using LLama;
using LLama.Common;
using LLama.Sampling;
using LLama.Transformers;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 基于 LLamaSharp + Qwen2.5-1.5B-Instruct GGUF 的本地翻译引擎。
/// 纯 CPU 可跑，模型 ~1.1GB，翻译一段话约 2-4 秒。
/// 用 GreedySampling（确定性输出），翻译不需要随机性。
///
/// 注意：
/// 1) 不能用 ChatSession 的默认 HistoryTransform（"User: / Assistant:" 纯文本），
///    Qwen2.5-Instruct 是 ChatML（&lt;|im_start|&gt;...&lt;|im_end|&gt;）指令微调的，给它纯文本模板
///    模型会把自己当成续写器，输出 "User:" 之类的角色标记。
///    这里直接用模型 GGUF 自带的聊天模板（LLamaTemplate）拼 prompt，无模板时回退 ChatML。
/// 2) ChatSession 会在其内部 History 里不断累积每次传入的消息，多次翻译后上下文越拉越长
///    且历史互相串扰。改为 StatelessExecutor：每次推理独立，天然无历史污染。
/// </summary>
public sealed class QwenGgufEngine : ITranslateEngine
{
    public string Id => "QwenGguf";
    public string DisplayName => "Qwen2.5 本地模型";

    private LLamaWeights? _weights;
    private StatelessExecutor? _executor;
    private TranslateConfig? _config;
    private string? _modelPath;
    private bool _useModelTemplate = true;
    private readonly SemaphoreSlim _translateLock = new(1, 1);

    public QwenGgufEngine()
    {
        // 构造时就解析模型路径：EnsureEngineAsync/GetEngineInfos 会先读 IsReady、通过后才 InitializeAsync。
        // 若等到 InitializeAsync 才赋值，IsReady 会因 _modelPath 为 null 误判成"模型未下载"。
        _config = AppState.Config?.Translate ?? new TranslateConfig();
        _modelPath = _config.GetModelPath(ModelLocator.GetModelsDirectory());
    }

    // 实时兜底：即使实例缓存期间配置被改（换模型文件），也能正确反映文件是否存在
    public bool IsReady
    {
        get
        {
            var cfg = AppState.Config?.Translate ?? _config ?? new TranslateConfig();
            var path = cfg.GetModelPath(ModelLocator.GetModelsDirectory());
            return File.Exists(path);
        }
    }

    public async Task InitializeAsync(IProgress<string>? progress, CancellationToken ct)
    {
        _config = AppState.Config?.Translate ?? new TranslateConfig();
        _modelPath = _config.GetModelPath(ModelLocator.GetModelsDirectory());

        if (!File.Exists(_modelPath))
            throw new FileNotFoundException("翻译模型文件不存在，请先下载。", _modelPath);

        progress?.Report("正在加载本地翻译模型（首次加载约需几秒）…");

        var config = _config;
        var modelPath = _modelPath;
        await Task.Run(() =>
        {
            // net8 下 LLamaSharp 0.30 引用的是 netstandard2.0 编译，不会自动定位 runtimes 下的原生库，
            // 先把对应 CPU 指令集的原生 DLL 放到 exe 目录，否则 NativeLibrary 类型初始化失败。
            LlamaNativeBootstrap.EnsureInitialized();

            var threads = config.ThreadCount > 0
                ? config.ThreadCount
                : Math.Max(2, Environment.ProcessorCount / 2);

            // llama.cpp 在 Windows 用窄字符 fopen，含中文的绝对路径会打不开模型；
            // 遇到非 ASCII 路径时切到模型目录、用相对文件名加载（filename 本身非 ASCII 时用 ASCII 硬链接）。
            var oldCwd = Environment.CurrentDirectory;
            var switchedCwd = false;
            try
            {
                var loadPath = modelPath;
                if (!LlamaNativeBootstrap.IsAscii(modelPath))
                {
                    var dir = Path.GetDirectoryName(modelPath)!;
                    var asciiName = LlamaNativeBootstrap.EnsureAsciiFileName(modelPath);
                    Directory.SetCurrentDirectory(dir);
                    switchedCwd = true;
                    loadPath = asciiName;
                }

                // 翻译按标点切句、单句很短，1024 上下文足够容纳 system+user prompt 与 512 token 译文。
                // 钳制上限确保老配置文件里残留的 4096 也能降到 1024：KV cache 从约 112MB 降到约 28MB。
                // 下限 512 兜底，避免异常配置导致模型无法加载。
                var contextSize = Math.Clamp(config.ContextSize, 512, 1024);

                var parameters = new ModelParams(loadPath)
                {
                    ContextSize = (uint)contextSize,
                    GpuLayerCount = config.GpuLayerCount,
                    Threads = threads
                };

                _weights = LLamaWeights.LoadFromFile(parameters);

                // StatelessExecutor 每次推理自行创建并释放 context，不保留历史。
                // ApplyTemplate 保持 false：prompt 由本类用 LLamaTemplate / ChatML 自己拼好。
                _executor = new StatelessExecutor(_weights, parameters);
            }
            finally
            {
                if (switchedCwd)
                {
                    try { Directory.SetCurrentDirectory(oldCwd); } catch { /* ignore */ }
                }
            }
        }, ct);

        // 检查模型是否带内嵌聊天模板（Qwen2.5/Llama3 等 Instruct GGUF 都有）
        try
        {
            var probe = new LLamaTemplate(_weights!.NativeHandle) { AddAssistant = true };
            probe.Add("user", "hello");
            _ = PromptTemplateTransformer.ToModelPrompt(probe);
            _useModelTemplate = true;
        }
        catch
        {
            _useModelTemplate = false;
        }

        progress?.Report("翻译模型已就绪");
    }

    public async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct)
    {
        if (_executor == null || _config == null)
            throw new InvalidOperationException("翻译引擎尚未初始化。");

        var sourceCode = ResolveSourceCode(text, from);
        var targetCode = string.IsNullOrWhiteSpace(to)
            ? (AppState.Config?.TargetLanguage ?? "zh-CN")
            : to.Trim();
        targetCode = LanguageCatalog.Get(targetCode).Code;
        if (LanguageCatalog.IsAuto(targetCode)) targetCode = "zh-CN";

        // 源/目标相同则自动翻到另一种，避免「把英文翻译成英文」这种无意义指令
        targetCode = LanguageCatalog.FlipTarget(targetCode, sourceCode);

        var sourceLang = LanguageCatalog.PromptName(sourceCode);
        var targetLang = LanguageCatalog.PromptName(targetCode);
        // 术语表（P0-2）：把用户配置的术语注入 system prompt，本地模型严格按指定译法输出
        var glossaryHint = (AppState.Config?.Translate ?? _config)?.BuildGlossaryHint() ?? string.Empty;

        var systemPrompt =
            "你是一个专业翻译引擎。只输出译文，不要解释、不要加引号、不要输出原文。" +
            $"把下面的{sourceLang}文本翻译成{targetLang}，保持原意和语气。" + glossaryHint;

        await _translateLock.WaitAsync(ct);
        try
        {
            var prompt = BuildPrompt(systemPrompt, text);

            var inferenceParams = new InferenceParams
            {
                MaxTokens = 512,
                AntiPrompts = new List<string>
                {
                    "<|im_end|>", "<|im_start|>", "<|eot_id|>", "<|start_header_id|>",
                    "<end_of_turn>", "<|endoftext|>", "\nUser:"
                },
                SamplingPipeline = new GreedySamplingPipeline()
            };

            var sb = new System.Text.StringBuilder();
            await foreach (var token in _executor.InferAsync(prompt, inferenceParams, ct))
            {
                sb.Append(token);
            }

            return CleanOutput(sb.ToString());
        }
        finally
        {
            _translateLock.Release();
        }
    }

    /// <summary>拼 prompt：优先模型自带聊天模板，失败则用 Qwen ChatML 格式</summary>
    private string BuildPrompt(string systemPrompt, string userText)
    {
        if (_useModelTemplate && _weights != null)
        {
            try
            {
                var template = new LLamaTemplate(_weights.NativeHandle) { AddAssistant = true };
                template.Add("system", systemPrompt);
                template.Add("user", userText);
                return PromptTemplateTransformer.ToModelPrompt(template);
            }
            catch
            {
                _useModelTemplate = false;
            }
        }

        // 回退：Qwen2.5 ChatML
        return
            $"<|im_start|>system\n{systemPrompt}<|im_end|>\n" +
            $"<|im_start|>user\n{userText}<|im_end|>\n" +
            "<|im_start|>assistant\n";
    }

    /// <summary>解析源语言统一代码；auto 时按中文字符占比判断</summary>
    private static string ResolveSourceCode(string text, string from)
    {
        var f = (from ?? string.Empty).Trim();
        if (!LanguageCatalog.IsAuto(f)) return LanguageCatalog.Get(f).Code;

        var chinese = 0;
        var letters = 0;
        foreach (var c in text)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) chinese++;
            if (char.IsLetter(c)) letters++;
        }
        return chinese > 0 && chinese * 2 >= Math.Max(1, letters) ? "zh-CN" : "en";
    }

    /// <summary>清洗模型输出：去掉可能包裹的引号、角色标记、多余提示前缀与空行</summary>
    private static string CleanOutput(string raw)
    {
        var result = raw.Trim();

        // 去掉残留的角色标记 / 特殊 token
        foreach (var marker in new[]
                 {
                     "<|im_end|>", "<|im_start|>", "<|eot_id|>", "<|start_header_id|>",
                     "<end_of_turn>", "<|endoftext|>"
                 })
        {
            result = result.Replace(marker, string.Empty);
        }
        result = result.Trim();
        if (result.StartsWith("assistant", StringComparison.OrdinalIgnoreCase))
            result = result["assistant".Length..].TrimStart(':', '\n', '\r', ' ').Trim();
        if (result.StartsWith("User:", StringComparison.OrdinalIgnoreCase))
            result = result["User:".Length..].Trim();

        if (result.StartsWith('"') && result.EndsWith('"') && result.Length >= 2)
            result = result[1..^1].Trim();

        foreach (var prefix in new[] { "译文：", "译文:", "翻译：", "翻译:", "Translation:", "Translation：" })
        {
            if (result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                result = result[prefix.Length..].Trim();
                break;
            }
        }
        return result;
    }

    /// <summary>是否有翻译正在进行。空闲卸载前检查，避免误伤正在使用的模型。</summary>
    public bool IsBusy => _translateLock.CurrentCount == 0;

    public async ValueTask DisposeAsync()
    {
        // 等待在途翻译结束再释放权重：空闲卸载/退出时不会把正在用的模型抽掉。
        await _translateLock.WaitAsync();
        try
        {
            _executor = null;
            _weights?.Dispose();
            _weights = null;
        }
        finally
        {
            _translateLock.Release();
            _translateLock.Dispose();
        }
    }
}

namespace SharpCapture.Services.Translation;

/// <summary>
/// 翻译引擎抽象。新增引擎只需实现此接口并注册到 TranslateEngineFactory，
/// 不改主流程代码。借鉴 TTime 的可插拔设计，用 C# 工厂模式实现。
/// </summary>
public interface ITranslateEngine : IAsyncDisposable
{
    /// <summary>引擎标识，对应配置里的 TranslateEngine</summary>
    string Id { get; }

    /// <summary>显示名称（设置面板/状态提示用）</summary>
    string DisplayName { get; }

    /// <summary>引擎是否已就绪（模型文件存在、可加载）</summary>
    bool IsReady { get; }

    /// <summary>初始化引擎（加载模型，可能耗时，须在后台线程调用）</summary>
    Task InitializeAsync(IProgress<string>? progress = null, CancellationToken ct = default);

    /// <summary>翻译单段文本。from/to 为语言代码（en/zh），由引擎决定是否使用。</summary>
    Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default);
}

/// <summary>翻译引擎工厂：字典注册，按 Id 创建实例</summary>
public static class TranslateEngineFactory
{
    private static readonly Dictionary<string, Func<ITranslateEngine>> Registry = new(StringComparer.OrdinalIgnoreCase);

    static TranslateEngineFactory()
    {
        // 注册内置引擎。新增引擎在这里加一行即可。
        Register("QwenGguf", () => new QwenGgufEngine());
        Register("Microsoft", () => new MicrosoftTranslateEngine());
        Register("Bilibili", () => new BilibiliTranslateEngine());
        Register("MyMemory", () => new MyMemoryTranslateEngine());
        Register("Google", () => new GoogleTranslateEngine());
        Register("OpenAiCompatible", () => new OpenAiCompatibleEngine());
    }

    public static void Register(string id, Func<ITranslateEngine> factory)
    {
        Registry[id] = factory;
    }

    public static ITranslateEngine? Create(string id)
    {
        return Registry.TryGetValue(id, out var factory) ? factory() : null;
    }

    public static IEnumerable<string> AvailableIds => Registry.Keys;
}

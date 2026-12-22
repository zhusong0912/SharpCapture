using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 在线翻译引擎公共基类：语言判定、HttpClient、超时、错误包装。
/// 具体实现只需调用 SendAsync 并解析各自接口返回。
/// </summary>
public abstract class OnlineEngineBase : ITranslateEngine
{
    private static readonly object HttpLock = new();
    private static HttpClient? _httpClient;
    private static bool _cachedUseProxy;
    private static int _cachedTimeoutSeconds = -1;

    public abstract string Id { get; }
    public abstract string DisplayName { get; }

    /// <summary>在线引擎无需本地模型，始终就绪（OpenAI 兼容引擎会额外检查 Key/地址）</summary>
    public virtual bool IsReady => true;

    protected static OnlineTranslateConfig OnlineConfig =>
        AppState.Config?.Online ?? new OnlineTranslateConfig();

    protected static TranslateConfig LocalConfig =>
        AppState.Config?.Translate ?? new TranslateConfig();

    public virtual Task InitializeAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report($"{DisplayName} 已就绪（在线服务，无需下载模型）");
        return Task.CompletedTask;
    }

    public abstract Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default);

    /// <summary>
    /// 解析源语言：from 非 auto 时按统一代码返回；auto/空时按中日韩字符占比推断。
    /// 返回 LanguageCatalog 的统一代码（zh-CN / zh-TW / en / ja / ko / ru…）。
    /// </summary>
    protected static string ResolveSource(string text, string from)
    {
        var f = (from ?? string.Empty).Trim();
        if (!LanguageCatalog.IsAuto(f)) return LanguageCatalog.Get(f).Code;

        // 自动识别：统计各语种字符占比，取最高者
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["zh-CN"] = 0, ["ja"] = 0, ["ko"] = 0, ["ru"] = 0, ["en"] = 0
        };
        var latin = 0;
        foreach (var c in text)
        {
            if (c is >= '\u4E00' and <= '\u9FFF') counts["zh-CN"]++;
            else if (c is >= '\u3040' and <= '\u30FF') counts["ja"]++;      // 平假名/片假名
            else if (c is >= '\uAC00' and <= '\uD7AF') counts["ko"]++;      // 韩文音节
            else if (c is >= '\u0400' and <= '\u04FF') counts["ru"]++;      // 西里尔字母
            else if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z') latin++;
        }
        counts["en"] = latin;

        var best = counts.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).FirstOrDefault();
        return best.Key ?? "en";
    }

    /// <summary>
    /// 解析目标语言：to 非空用它；否则读配置里的目标语言。源/目标相同则自动翻到另一种。
    /// 返回 LanguageCatalog 的统一代码。
    /// </summary>
    protected static string ResolveTarget(string to, string source)
    {
        var target = string.IsNullOrWhiteSpace(to)
            ? (AppState.Config?.TargetLanguage ?? "zh-CN")
            : to.Trim();
        target = LanguageCatalog.Get(target).Code;
        if (LanguageCatalog.IsAuto(target)) target = "zh-CN"; // 目标语言不参与自动识别
        return LanguageCatalog.FlipTarget(target, source);
    }

    /// <summary>获取带统一超时与代理设置的 HttpClient（按「代理开关 + 超时」缓存，设置改动后自动重建）</summary>
    protected static HttpClient GetHttp()
    {
        lock (HttpLock)
        {
            var useProxy = OnlineConfig.UseSystemProxy;
            var seconds = Math.Clamp(OnlineConfig.TimeoutSeconds, 5, 120);

            // 缓存命中需同时满足：代理开关与超时都未变（旧版只看代理开关，改超时需重启才生效）
            if (_httpClient != null && _cachedUseProxy == useProxy && _cachedTimeoutSeconds == seconds)
                return _httpClient;

            var handler = new HttpClientHandler { UseProxy = useProxy };
            if (useProxy)
            {
                // 跟随系统代理，但 NuGet/本地回环不走代理
                handler.Proxy = WebRequest.DefaultWebProxy;
            }

            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(seconds)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 SharpCapture/1.0");

            // 不主动 Dispose 旧 client：可能仍有在途请求引用它，交给 GC 回收，避免设置变更时打断正在进行的翻译
            _httpClient = client;
            _cachedUseProxy = useProxy;
            _cachedTimeoutSeconds = seconds;
            return client;
        }
    }

    /// <summary>把 HTTP/JSON 异常包装成对用户友好的消息，便于上层判断并回退</summary>
    protected static Exception TranslateFailure(string engineName, Exception ex)
    {
        var reason = ex switch
        {
            TaskCanceledException => "请求超时或服务不可达",
            HttpRequestException h => h.InnerException is SocketException ? "网络连接失败" : h.Message,
            JsonException => "接口返回格式异常",
            _ => ex.Message
        };
        return new InvalidOperationException($"{engineName}翻译失败：{reason}", ex);
    }

    /// <summary>清理译文：去掉外层引号、可能的前缀</summary>
    protected static string Clean(string? raw)
    {
        var result = (raw ?? string.Empty).Trim();
        if (result.StartsWith('"') && result.EndsWith('"') && result.Length >= 2)
            result = result[1..^1].Trim();
        foreach (var prefix in new[] { "译文：", "译文:", "翻译：", "翻译:" })
        {
            if (result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                result = result[prefix.Length..].Trim();
                break;
            }
        }
        return result;
    }

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

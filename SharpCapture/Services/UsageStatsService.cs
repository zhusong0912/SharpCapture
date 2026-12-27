using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpCapture.Models;

namespace SharpCapture.Services;

/// <summary>
/// 最小化匿名使用统计：只上报「随机安装 ID + 版本号」，用于统计安装量、日活/月活与版本分布。
/// 绝不采集：截屏/翻译/OCR 内容、窗口标题、文件路径、用户名、硬件信息、IP；服务端也不落 IP。
/// 关闭统计后不再发起任何请求；匿名 ID 与设备无关，可随时重置。
///
/// 支持两种后端（在 %APPDATA%\SharpCapture\stats_endpoint.txt 第一行配置，无需重编译）：
/// 1) 百度统计永久免费：填 32 位站点 ID（si），或 https://hm.baidu.com/hm.js?站点ID
///    -> 以「访问 /v/版本号 页面」的方式上报，Cookie HMACCOUNT 用本地随机安装 ID，
///       后台可直接看独立访客（安装量/日活）与页面路径（版本分布）。
/// 2) 自建 JSON 接口：填完整 http(s) URL -> 保持原 POST {"id","v"} 行为。
/// 留空则完全不发起网络请求。
/// </summary>
public static class UsageStatsService
{
    /// <summary>默认上报地址（留空时完全不发起网络请求）</summary>
    public const string DefaultEndpoint = "";

    private const string BaiduGifUrl = "https://hm.baidu.com/hm.gif";
    private const string VirtualSiteHost = "https://sharpcapture.com";
    private static readonly Regex BaiduSiRegex = new(@"(?:[?&](?:si=)?|^)([a-fA-F0-9]{32})(?:$|[&#])", RegexOptions.Compiled);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private enum EndpointKind { None, Baidu, JsonPost }

    private static (EndpointKind Kind, string Value) ResolveEndpoint()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SharpCapture", "stats_endpoint.txt");
            if (File.Exists(path))
            {
                var raw = (File.ReadAllLines(path).FirstOrDefault() ?? string.Empty).Trim();
                if (raw.Length == 0) return (EndpointKind.None, string.Empty);

                // 直接填 32 位站点签名（si）
                if (BaiduSiRegex.IsMatch(raw) && raw.Length == 32)
                    return (EndpointKind.Baidu, raw);

                if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    // 百度统计代码地址（hm.baidu.com/hm.js?站点ID 或 hm.gif?si=站点ID）
                    if (uri.Host.EndsWith("baidu.com", StringComparison.OrdinalIgnoreCase))
                    {
                        var m = BaiduSiRegex.Match(uri.PathAndQuery);
                        if (m.Success) return (EndpointKind.Baidu, m.Groups[1].Value);
                    }
                    return (EndpointKind.JsonPost, raw);
                }
            }
        }
        catch { /* 读取失败时退回默认地址 */ }
        return (EndpointKind.None, DefaultEndpoint);
    }

    /// <summary>每天首次启动上报一次；失败静默忽略，不影响任何功能</summary>
    public static async Task ReportIfNeededAsync(AppConfig config)
    {
        var (kind, value) = ResolveEndpoint();
        if (!config.AnonymousStatsEnabled || kind == EndpointKind.None) return;

        if (string.IsNullOrWhiteSpace(config.StatsInstallId))
        {
            config.StatsInstallId = Guid.NewGuid().ToString("N");
            ConfigService.Save(config);
        }

        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (string.Equals(config.StatsLastReportDate, today, StringComparison.Ordinal)) return;

        try
        {
            bool ok = kind == EndpointKind.Baidu
                ? await ReportToBaiduAsync(value, config)
                : await ReportToJsonEndpointAsync(value, config);

            if (ok)
            {
                config.StatsLastReportDate = today;
                ConfigService.Save(config);
            }
        }
        catch
        {
            // 统计失败绝不影响软件使用；下次启动会再试
        }
    }

    /// <summary>
    /// 百度统计：以一次虚拟页面浏览上报，安装 ID 作为 HMACCOUNT 访客标识，
    /// 版本号放在虚拟页面路径里（/v/0.2.3），后台按「页面路径」即可看版本分布。
    /// </summary>
    private static async Task<bool> ReportToBaiduAsync(string si, AppConfig config)
    {
        var version = AppInfo.Version.ToString(3);
        var page = $"{VirtualSiteHost}/v/{version}";
        var rnd = BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0);
        var url = $"{BaiduGifUrl}?cc=1&ck=1&cl=24-bit&si={si}" +
                  $"&u={Uri.EscapeDataString(page)}" +
                  $"&rnd={rnd}&lt={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Cookie", "HMACCOUNT=" + config.StatsInstallId);
        request.Headers.TryAddWithoutValidation("Referer", VirtualSiteHost + "/");
        using var response = await Http.SendAsync(request);
        return response.IsSuccessStatusCode;
    }

    /// <summary>自建 JSON 接口：POST {"id": 随机安装ID, "v": 版本号}</summary>
    private static async Task<bool> ReportToJsonEndpointAsync(string endpoint, AppConfig config)
    {
        var payload = JsonSerializer.Serialize(new
        {
            id = config.StatsInstallId,
            v = AppInfo.Version.ToString(3)
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync(endpoint, content);
        return response.IsSuccessStatusCode;
    }

    /// <summary>重置匿名 ID（相当于一台「新安装」，仅用于用户主动清理统计身份）</summary>
    public static void ResetInstallId(AppConfig config)
    {
        config.StatsInstallId = Guid.NewGuid().ToString("N");
        config.StatsLastReportDate = string.Empty;
        ConfigService.Save(config);
    }
}

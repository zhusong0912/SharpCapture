using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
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
/// 默认后端：百度统计（站点 ID 已内置，下载即用，用户无需任何配置）。
/// 如需改用其它后端或停用，可在 %APPDATA%\SharpCapture\stats_endpoint.txt 第一行覆盖（无需重编译）：
/// 1) 32 位站点 ID（si）或 https://hm.baidu.com/hm.js?站点ID -> 百度统计；
/// 2) 其它 http(s) URL -> 自建 JSON 接口，POST {"id","v"}；
/// 3) 文件留空 / off / none -> 完全不发起网络请求。
/// </summary>
public static class UsageStatsService
{
    /// <summary>内置百度统计站点 ID（站点域名 sharpcapture.com，对应 hm.js?si 后 32 位）</summary>
    private const string DefaultBaiduSi = "16ec6296f2190b6f530ecdb082c2ee21";

    private const string BaiduGifUrl = "https://hm.baidu.com/hm.gif";
    private const string VirtualSiteHost = "https://sharpcapture.com";
    // 百度统计会过滤空 User-Agent 的请求（返回 200 GIF 但不计入报表），这里带上常见桌面浏览器 UA 与基础屏幕参数
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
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

                // 文件留空或写 off/none：显式停用上报（便于本地调试或彻底关闭）
                if (raw.Length == 0 || raw.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                    raw.Equals("none", StringComparison.OrdinalIgnoreCase))
                    return (EndpointKind.None, string.Empty);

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
        catch { /* 读取失败时退回内置默认 */ }

        // 没有 stats_endpoint.txt：默认走内置百度统计站点
        return DefaultBaiduSi.Length == 32
            ? (EndpointKind.Baidu, DefaultBaiduSi)
            : (EndpointKind.None, string.Empty);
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
            // 从未成功上报过 = 该安装首次出现在报表里，lv=1（新访客）；之后每天 lv=3（老访客新会话）
            var firstReport = string.IsNullOrEmpty(config.StatsLastReportDate);
            bool ok = kind == EndpointKind.Baidu
                ? await ReportToBaiduAsync(value, config, firstReport)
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
    /// 百度统计：以一次虚拟页面浏览上报，安装 ID 派生的访客标识作为 HMACCOUNT，
    /// 版本号放在虚拟页面路径里（/v/0.2.4），后台按「受访页面」即可看版本分布。
    /// 参数对齐 hm.js 1.3.2（m.ra 参数表）：hca=访客标识（16 位十六进制，同时带 Cookie 双保险）、
    /// cc=1 允许 Cookie（hm.js 通过读写测试 Cookie 得到）、si=站点 ID、u=页面地址、tt=页面标题、
    /// lv=1 首次新访客 / 3 老访客新会话（老访客同时带 lt=上次访问时间戳）、et=0 带页面标题。
    /// </summary>
    private static async Task<bool> ReportToBaiduAsync(string si, AppConfig config, bool firstVisit)
    {
        var version = AppInfo.Version.ToString(3);
        var page = $"{VirtualSiteHost}/v/{version}";
        var title = $"{AppInfo.DisplayName} v{version}";
        var visitor = GetBaiduVisitorId(config.StatsInstallId);
        var rnd = BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) % 2147483647;
        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var lv = firstVisit ? 1 : 3; // 1=新访客；3=老访客（新会话）；2=会话内后续 PV，这里每天只报一次用不到
        var ltPart = string.Empty;
        if (!firstVisit &&
            DateTime.TryParseExact(config.StatsLastReportDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var lastDate))
        {
            var lastLocal = new DateTime(lastDate.Year, lastDate.Month, lastDate.Day, 0, 0, 0, DateTimeKind.Local);
            ltPart = "&lt=" + new DateTimeOffset(lastLocal).ToUnixTimeSeconds();
        }
        var url = $"{BaiduGifUrl}?hca={visitor}&cc=1&ck=1&cl=24-bit&ds=1920x1080&vl=900" +
                  $"&et=0&ja=0&ln=zh-cn&lo=0&rnd={rnd}&si={si}&v=1.3.2&lv={lv}" +
                  $"&sn={nowSec % 65535}&r=0&ww=1280{ltPart}" +
                  $"&u={Uri.EscapeDataString(page)}&tt={Uri.EscapeDataString(title)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/svg+xml,image/*,*/*;q=0.8");
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        request.Headers.TryAddWithoutValidation("Referer", page);
        // hm.js 里 hca 取自 HMACCOUNT（Cookie / localStorage），这里同时带 Cookie，避免百度只认其中一处
        request.Headers.TryAddWithoutValidation("Cookie", "HMACCOUNT=" + visitor);
        using var response = await Http.SendAsync(request);
        return response.IsSuccessStatusCode;
    }

    /// <summary>把 32 位安装 ID 映射成百度统计 HMACCOUNT 格式（16 位大写十六进制），同机稳定、与设备无关</summary>
    private static string GetBaiduVisitorId(string installId)
    {
        var hex = new string((installId ?? string.Empty).Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length >= 16) return hex[..16];
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(installId ?? string.Empty));
        return Convert.ToHexString(hash, 0, 8);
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

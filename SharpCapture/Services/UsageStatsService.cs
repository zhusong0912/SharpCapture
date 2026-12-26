using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services;

/// <summary>
/// 最小化匿名使用统计：只上报「随机安装 ID + 版本号」，用于统计安装量、日活/月活与版本分布。
/// 绝不采集：截屏/翻译/OCR 内容、窗口标题、文件路径、用户名、硬件信息、IP；服务端也不落 IP。
/// 关闭统计后不再发起任何请求；匿名 ID 与设备无关，可随时重置。
/// </summary>
public static class UsageStatsService
{
    /// <summary>
    /// 默认上报地址（留空时完全不发起网络请求）。
    /// 部署后端后无需重编译：在 %APPDATA%\SharpCapture\stats_endpoint.txt 第一行写入地址即可生效，
    /// 想换后端或临时停止上报，改这个文件或清空内容即可。
    /// </summary>
    public const string DefaultEndpoint = "";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private static string ResolveEndpoint()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SharpCapture", "stats_endpoint.txt");
            if (File.Exists(path))
            {
                string url = File.ReadAllLines(path).FirstOrDefault()?.Trim() ?? string.Empty;
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                    return url;
            }
        }
        catch { /* 读取失败时退回默认地址 */ }
        return DefaultEndpoint;
    }

    /// <summary>每天首次启动上报一次；失败静默忽略，不影响任何功能</summary>
    public static async Task ReportIfNeededAsync(AppConfig config)
    {
        var endpoint = ResolveEndpoint();
        if (!config.AnonymousStatsEnabled || string.IsNullOrWhiteSpace(endpoint)) return;

        if (string.IsNullOrWhiteSpace(config.StatsInstallId))
        {
            config.StatsInstallId = Guid.NewGuid().ToString("N");
            ConfigService.Save(config);
        }

        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (string.Equals(config.StatsLastReportDate, today, StringComparison.Ordinal)) return;

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                id = config.StatsInstallId,
                v = AppInfo.Version.ToString(3)
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(endpoint, content);
            if (response.IsSuccessStatusCode)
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

    /// <summary>重置匿名 ID（相当于一台「新安装」，仅用于用户主动清理统计身份）</summary>
    public static void ResetInstallId(AppConfig config)
    {
        config.StatsInstallId = Guid.NewGuid().ToString("N");
        config.StatsLastReportDate = string.Empty;
        ConfigService.Save(config);
    }
}

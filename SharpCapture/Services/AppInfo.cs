using System.Reflection;

namespace SharpCapture.Services;

/// <summary>
/// 应用元信息（名称、版本号、更新仓库地址）。
/// 版本号在编译时由 SharpCapture.csproj 从 version.ini 注入到程序集元数据，
/// 运行期统一从这里读取，界面显示、托盘提示和远程更新比较都使用同一份值。
/// </summary>
public static class AppInfo
{
    public const string DisplayName = "锐截 SharpCapture";
    public const string RepoOwner = "zhusong0912";
    public const string RepoName = "SharpCapture";

    /// <summary>Gitee 镜像仓库（与 GitHub 同步双发，专供国内检查更新与高速下载）。
    /// 若你的 Gitee 用户名与 GitHub 不同，只需修改下面两个常量。</summary>
    public const string GiteeOwner = "zs474756185";
    public const string GiteeRepo = "SharpCapture";

    /// <summary>当前程序集的四段版本号（0.1.0.0）</summary>
    public static Version Version { get; } = ResolveVersion();

    /// <summary>界面显示用版本号，如 v0.1.0</summary>
    public static string VersionText { get; } = FormatVersion(Version);

    /// <summary>GitHub 仓库主页</summary>
    public static string RepoUrl => $"https://github.com/{RepoOwner}/{RepoName}";

    /// <summary>GitHub Releases 页面（手动下载入口）</summary>
    public static string ReleasesUrl => $"https://github.com/{RepoOwner}/{RepoName}/releases";

    /// <summary>最新 Release 的 GitHub API 地址（备用源）</summary>
    public static string LatestReleaseApiUrl => $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    /// <summary>Gitee 仓库主页</summary>
    public static string GiteeRepoUrl => $"https://gitee.com/{GiteeOwner}/{GiteeRepo}";

    /// <summary>Gitee 发行版页面</summary>
    public static string GiteeReleasesUrl => $"https://gitee.com/{GiteeOwner}/{GiteeRepo}/releases";

    /// <summary>最新 Release 的 Gitee API 地址（国内首选源）</summary>
    public static string GiteeLatestReleaseApiUrl =>
        $"https://gitee.com/api/v5/repos/{GiteeOwner}/{GiteeRepo}/releases/latest";

    /// <summary>把版本格式化为 vMajor.Minor.Build（忽略第四段修订号）</summary>
    public static string FormatVersion(Version version)
    {
        var build = version.Build >= 0 ? version.Build : 0;
        return $"v{version.Major}.{version.Minor}.{build}";
    }

    private static Version ResolveVersion()
    {
        var asm = Assembly.GetExecutingAssembly();

        // 优先使用 InformationalVersion（csproj 的 Version 属性，形如 0.1.0，可能带 +git 哈希）
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var clean = info.Split('+')[0].Trim();
            if (Version.TryParse(clean, out var parsed))
                return parsed;
        }

        return asm.GetName().Version ?? new Version(0, 0, 0, 0);
    }
}

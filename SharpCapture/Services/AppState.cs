using SharpCapture.Models;

namespace SharpCapture.Services;

/// <summary>
/// 全局运行时状态：持有当前配置。配置改动后即时生效由各服务重新读取本类实现。
/// 这是阶段 01 遗留设计——ConfigService 负责持久化，AppState 负责运行时共享。
/// </summary>
public static class AppState
{
    public static AppConfig? Config { get; set; }
}

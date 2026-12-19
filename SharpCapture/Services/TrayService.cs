using System.Windows;
using System.Windows.Forms;
using SharpCapture.Models;

namespace SharpCapture.Services;

/// <summary>
/// 系统托盘服务。用 WinForms NotifyIcon（WPF 无原生托盘控件）。
/// 注意：System.Windows.Forms.MenuItem 与 WPF 同名类型，此处全用 Forms 命名空间限定。
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly System.Drawing.Icon? _appIcon;
    private bool _disposed;

    /// <summary>菜单点击回调：参数为菜单项标识</summary>
    public event Action<string>? MenuClicked;

    public TrayService()
    {
        _appIcon = LoadAppIcon();
        _notifyIcon = new NotifyIcon
        {
            Text = $"{AppInfo.DisplayName} {AppInfo.VersionText}",
            Icon = _appIcon ?? System.Drawing.SystemIcons.Application,
            Visible = true
        };

        var menu = new ContextMenuStrip();
        // 顶部只读显示应用名与当前版本，方便用户确认版本
        menu.Items.Add(new ToolStripMenuItem($"{AppInfo.DisplayName} {AppInfo.VersionText}") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("截图 (Alt+X)", null, (_, _) => MenuClicked?.Invoke("Screenshot"));
        menu.Items.Add("截图翻译 (Alt+W)", null, (_, _) => MenuClicked?.Invoke("ScreenshotTranslate"));
        menu.Items.Add("划词翻译 (Alt+E)", null, (_, _) => MenuClicked?.Invoke("ChoiceTranslate"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("显示主窗", null, (_, _) => MenuClicked?.Invoke("ShowMain"));
        menu.Items.Add("设置", null, (_, _) => MenuClicked?.Invoke("Settings"));
        menu.Items.Add("检查更新", null, (_, _) => MenuClicked?.Invoke("CheckUpdate"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => MenuClicked?.Invoke("Exit"));

        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.DoubleClick += (_, _) => MenuClicked?.Invoke("ShowMain");
        _notifyIcon.BalloonTipClicked += (_, _) => MenuClicked?.Invoke("CheckUpdate");
    }

    /// <summary>启动后台检查发现新版本时弹出托盘气泡，点击气泡打开设置-关于与更新页</summary>
    public void ShowUpdateAvailable(UpdateInfo update)
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.BalloonTipTitle = "发现新版本";
            _notifyIcon.BalloonTipText = $"{AppInfo.DisplayName} {update.VersionText} 已发布，点击查看并更新";
            _notifyIcon.BalloonTipIcon = ToolTipIcon.Info;
            _notifyIcon.ShowBalloonTip(8000);
        }
        catch { /* 托盘气泡失败不影响主流程 */ }
    }

    /// <summary>从内嵌资源加载应用图标（小图标尺寸，保证托盘 16/20px 清晰）；失败则返回 null 由调用方回退系统图标</summary>
    private static System.Drawing.Icon? LoadAppIcon()
    {
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (res?.Stream == null) return null;
            using var ms = new System.IO.MemoryStream();
            res.Stream.CopyTo(ms);
            ms.Position = 0;
            var size = System.Windows.Forms.SystemInformation.SmallIconSize;
            return new System.Drawing.Icon(ms, size);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _appIcon?.Dispose();
    }
}

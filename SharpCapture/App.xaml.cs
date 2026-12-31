using System.Linq;
using System.Windows;
using SharpCapture.Models;
using SharpCapture.Services;
using SharpCapture.Services.Translation;
using SharpCapture.Views;

namespace SharpCapture;

/// <summary>
/// 应用入口与协调中心。
/// 职责：DPI 感知、单实例、服务初始化、热键分发、全局 Ctrl 转发、托盘菜单、翻译编排。
/// </summary>
public partial class App : System.Windows.Application
{
    private static Mutex? _singleInstanceMutex;
    private SingleInstanceService? _singleInstance;
    private string[]? _startupArgs;

    private HotkeyService? _hotkeyService;
    private GlobalKeyboardHook? _keyboardHook;
    private PinWindowManager? _pinManager;
    private TrayService? _tray;
    private AppConfig? _config;
    private CaptureOverlayWindow? _overlay;

    // 阶段 02：翻译编排与浮窗管理
    private TranslateWorkflow? _workflow;
    private readonly List<TranslateWindow> _translateWindows = new();
    private CancellationTokenSource? _translateCts; // 当前在途翻译的取消源
    private bool _isTakingSelection; // 划词取词进行中，防止热键重入

    // 滚动长截图
    private CancellationTokenSource? _scrollCts;
    private bool _scrollCapturing;

    // 延时截图倒计时
    private CancellationTokenSource? _countdownCts;
    private CountdownWindow? _countdownWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 1. DPI 感知必须在创建任何窗口前设置
        Win32Api.SetProcessDpiAwarenessContext(Win32Api.DpiAwarenessPerMonitorV2);

        // 2. 单实例检查：已在运行时通过命名管道把启动参数转发给现有实例（唤起主窗或执行动作）
        _singleInstance = new SingleInstanceService();
        _singleInstanceMutex = new Mutex(true, "SharpCapture_SingleInstance", out var createdNew);
        if (!createdNew)
        {
            var forwarded = BuildStartupCommand(e.Args);
            if (_singleInstance.TrySend(forwarded))
            {
                Shutdown();
                return;
            }
            System.Windows.MessageBox.Show("锐截已在运行", "锐截 SharpCapture", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        _startupArgs = e.Args;
        _singleInstance.CommandReceived += cmd =>
            Dispatcher.BeginInvoke(new Action(() => HandleExternalCommand(cmd)));
        _singleInstance.StartListener();

        base.OnStartup(e);

        // 全局异常兜底：任何未处理异常都不允许让进程静默退出。
        // 程序退出的唯一入口是托盘右键菜单「退出」。
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            LogCrash("DispatcherUnhandledException", args.Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            LogCrash("UnobservedTaskException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogCrash("UnhandledException", ex);
        };

        // 3. 加载配置
        _config = ConfigService.Load();
        AppState.Config = _config;

        // URL 协议注册状态同步（P0-8）：设置页开启过则确保当前用户注册表项存在
        if (_config.RegisterUrlProtocol) ProtocolService.SetRegistered(true);

        // 4. 初始化贴图管理器（点击穿透模式按配置启用，P0-6）
        _pinManager = new PinWindowManager { ClickThrough = _config.PinClickThrough };

        // 5. 全局键盘钩子：仅在需要全局捕获 Esc（倒计时/滚动长截图）时按需安装，
        //    平时不挂全局键盘钩子，减少常驻开销与被安全软件误报的风险
        _keyboardHook = new GlobalKeyboardHook();
        _keyboardHook.KeyEvent += OnGlobalKeyEvent;
        UpdateKeyHookInstallState(); // 贴图点击穿透模式需要常驻监听 Ctrl

        // 6. 全局热键
        _hotkeyService = new HotkeyService();
        _hotkeyService.Initialize(OnHotkeyTriggered, OnHotkeyConflict);
        _hotkeyService.RegisterAll(_config.Hotkeys);

        // 7. 托盘
        if (_config.ShowTrayIcon) CreateTray();

        // 8. 主窗口隐藏启动（常驻托盘）
        var main = new MainWindow();
        MainWindow = main;
        main.Hide();

        // 9. 后台静默检查远程更新（默认开启自动更新则后台下载安装包；关闭时仅弹托盘气泡）
        if (_config.AutoUpdateEnabled || _config.ShowTrayIcon)
            _ = CheckUpdatesOnStartupAsync();

        // 10. 后台静默上报匿名启动计数（每天最多一次，可在设置页关闭）
        _ = ReportUsageStatsAsync();

        // 11. 处理启动参数（命令行 / URL 协议）：如 SharpCapture.exe --translate 或 sharpcapture://capture
        if (_startupArgs != null && _startupArgs.Length > 0)
        {
            var command = BuildStartupCommand(_startupArgs);
            Dispatcher.BeginInvoke(new Action(() => HandleExternalCommand(command)));
        }

    }

    /// <summary>创建托盘并挂上固定区域 / 最近截图的动态菜单数据源（P0-3、P0-4）</summary>
    private void CreateTray()
    {
        if (_tray != null) return;
        _tray = new TrayService(_config?.Hotkeys);
        _tray.RegionsProvider = () => _config?.CaptureRegions ?? new List<CaptureRegionPreset>();
        _tray.CaptureHistoryProvider = CaptureHistoryService.LoadAll;
        _tray.MenuClicked += OnTrayMenuClicked;
    }

    /// <summary>把启动参数 / URL 协议解析为内部命令；无有效参数时视为「显示主窗」</summary>
    private static string BuildStartupCommand(string[]? args)
    {
        if (args == null) return "show";
        foreach (var arg in args)
        {
            if (ProtocolService.TryParseArgument(arg, out var action))
                return action;
        }
        return "show";
    }

    /// <summary>处理第二实例转发 / 命令行 / URL 协议的命令（P0-8、P0-9）</summary>
    private void HandleExternalCommand(string command)
    {
        switch (command)
        {
            case "capture": StartCapture(); break;
            case "copy": StartCapture("Copy"); break;
            case "save": StartCapture("Save"); break;
            case "pin": StartCapture("Pin"); break;
            case "ocr": StartCapture("Ocr"); break;
            case "translate": StartCapture("Translate"); break;
            case "scroll": StartCapture("Scroll"); break;
            case "settings":
                try { OpenSettings().ShowDialog(); }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show("打开设置失败：" + ex.Message, "锐截 SharpCapture",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                break;
            default:
                ShowMainWindow();
                break;
        }
    }

    /// <summary>唤起已运行实例的主窗口（托盘 / 二次启动 / 命令行）</summary>
    private void ShowMainWindow()
    {
        try
        {
            if (MainWindow == null) return;
            MainWindow.Show();
            if (MainWindow.WindowState == WindowState.Minimized)
                MainWindow.WindowState = WindowState.Normal;
            MainWindow.Activate();
            Win32Api.ForceForegroundWindow(new System.Windows.Interop.WindowInteropHelper(MainWindow).Handle);
        }
        catch { /* 唤起失败不影响使用 */ }
    }

    /// <summary>按固定区域预设直接开始截图（P0-3），显示器布局变化导致区域无效时退回普通截图</summary>
    private void StartPresetCapture(CaptureRegionPreset preset)
    {
        if (_overlay != null) return;
        var rect = new System.Drawing.Rectangle(preset.X, preset.Y, preset.Width, preset.Height);
        var vb = WindowDetector.GetVirtualScreenBounds();
        if (rect.Width < 4 || rect.Height < 4 || System.Drawing.Rectangle.Intersect(rect, vb).Width < 4)
        {
            System.Windows.MessageBox.Show($"固定区域「{preset.Name}」已超出当前屏幕范围（可能显示器或缩放已变化），请重新框选后按 P 保存。",
                "锐截 SharpCapture", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        System.Drawing.Bitmap? preCaptured = null;
        try
        {
            var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
            preCaptured = ScreenCaptureService.CaptureRegion(vs.X, vs.Y, vs.Width, vs.Height);
        }
        catch
        {
            preCaptured?.Dispose();
            preCaptured = null;
        }
        _overlay = new CaptureOverlayWindow
        {
            InitialForegroundWindow = Win32Api.GetForegroundWindow(),
            PreCapturedBitmap = preCaptured,
            PresetPhysicalRegion = rect
        };
        _overlay.ActionRequested += OnCaptureAction;
        _overlay.ScrollCaptureRequested += OnScrollCaptureRequested;
        _overlay.Cancelled += (_, _) => { _overlay = null; };
        _overlay.Closed += (_, _) => { _overlay = null; };
        _overlay.Show();
        _overlay.Activate();
    }

    /// <summary>OCR 模型状态变化（引擎释放/切换等），设置页据此实时刷新显示</summary>
    public event Action? OcrModelStateChanged;

    private void NotifyOcrModelStateChanged()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
            OcrModelStateChanged?.Invoke();
        else
            dispatcher.BeginInvoke(new Action(() => OcrModelStateChanged?.Invoke()));
    }

    /// <summary>供设置页查询：当前实际使用/即将使用的 OCR 识别模型与各模型是否已下载</summary>
    public OcrModelStatus GetOcrModelStatus()
    {
        var lang = _config?.OcrLanguage ?? "ch";
        var recModel = _config?.OcrRecModel ?? OcrModelDownloadService.ModelKeyMobile;
        // 若 OCR 引擎已加载，取实际加载的模型；否则按用户选择与磁盘文件推断下一次识别会加载的模型
        var activeFile = _workflow?.ActiveOcrModelFileName;
        var isLoaded = activeFile != null;
        var resolved = activeFile ?? OcrService.ResolveRecModelFileName(lang, recModel);
        var svc = new OcrModelDownloadService();
        return new OcrModelStatus(
            DisplayName: OcrService.GetModelDisplayName(resolved),
            FileName: resolved,
            IsLoaded: isLoaded,
            V6Downloaded: svc.IsV6Ready(),
            ServerDownloaded: svc.IsServerReady(),
            IsChineseLanguage: lang.Equals("ch", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>延迟几秒上报最小化匿名统计，失败静默忽略，不影响启动与使用</summary>
    private async Task ReportUsageStatsAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (_config != null) await UsageStatsService.ReportIfNeededAsync(_config);
        }
        catch { /* 后台统计失败静默忽略 */ }
    }

    /// <summary>启动后延迟检查新版本：开启自动更新时后台下载安装包并询问安装；关闭时仅弹托盘气泡提醒</summary>
    private async Task CheckUpdatesOnStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(6));
            var config = _config;
            if (config == null || (!config.AutoUpdateEnabled && !config.ShowTrayIcon)) return;

            var source = string.IsNullOrWhiteSpace(config.UpdateDownloadSource) ? "auto" : config.UpdateDownloadSource;
            var result = await UpdateService.CheckForUpdatesAsync(preferredSource: source);
            if (!result.Success || !result.HasUpdate || result.Latest == null) return;
            var info = result.Latest;

            if (!config.AutoUpdateEnabled)
            {
                _tray?.ShowUpdateAvailable(info);
                return;
            }

            await AutoDownloadAndPromptAsync(info, source);
        }
        catch { /* 后台检查失败静默忽略，不影响正常使用 */ }
    }

    private async Task AutoDownloadAndPromptAsync(UpdateInfo info, string downloadSource)
    {
        try
        {
            // 已下载过且大小一致会直接命中缓存；与手动下载串行互斥
            var installerPath = await UpdateService.DownloadInstallerAsync(
                info, progress: null, ct: default, preferredSource: downloadSource);

            await Dispatcher.InvokeAsync(() =>
            {
                _tray?.ShowUpdateDownloaded(info.VersionText);

                // 正在截图/标注时不弹模态框打断操作，仅发托盘气泡；用户可稍后点气泡去安装
                if (_overlay != null || _scrollCapturing) return;

                var confirm = System.Windows.MessageBox.Show(
                    $"新版本 {info.VersionText} 安装包已自动下载完成。\n\n" +
                    "点击「是」立即关闭程序并安装更新，安装完成后会自动重新打开。\n" +
                    "点击「否」暂不安装（之后可重启程序，或点托盘气泡到「关于与更新」页安装）。",
                    $"发现新版本 {info.VersionText} - {AppInfo.DisplayName}",
                    MessageBoxButton.YesNo, MessageBoxImage.Question);

                if (confirm == MessageBoxResult.Yes)
                {
                    UpdateService.RunInstaller(installerPath);
                    Shutdown();
                }
            });
        }
        catch
        {
            // 自动下载失败静默忽略，下次启动或手动检查时再试，不打扰用户
        }
    }

    /// <summary>全局按键：滚动长截图/倒计时进行中 Esc 取消；点击穿透模式下 Ctrl 按下/松开切换贴图交互</summary>
    private void OnGlobalKeyEvent(int vk, bool pressed)
    {
        // VK_CONTROL / VK_LCONTROL / VK_RCONTROL：按住 Ctrl 临时恢复贴图交互（P0-6）
        if (vk == 0x11 || vk == 0xA2 || vk == 0xA3)
        {
            _pinManager?.OnCtrlStateChanged(pressed);
            return;
        }
        if (pressed && vk == 0x1B) // VK_ESCAPE
        {
            if (_scrollCts != null)
            {
                try { _scrollCts.Cancel(); } catch { /* ignore */ }
            }
            if (_countdownCts != null)
            {
                try { _countdownCts.Cancel(); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>按需安装/卸载全局键盘钩子：倒计时、滚动长截图或贴图穿透模式需要常驻监听</summary>
    private void UpdateKeyHookInstallState()
    {
        if (_keyboardHook == null) return;
        var needed = _countdownWindow != null || _scrollCapturing ||
                     (_pinManager?.Count > 0 && _config?.PinClickThrough == true);
        // Install 内部幂等（已安装直接返回）；Dispose 幂等卸载
        if (needed) _keyboardHook.Install();
        else _keyboardHook.Dispose();
    }

    /// <summary>热键触发分发</summary>
    private void OnHotkeyTriggered(HotkeyConfig config)
    {
        switch (config.Action)
        {
            case "Screenshot":
                StartCapture();
                break;
            case "DelayScreenshot":
                _ = DelayScreenshotAsync();
                break;
            case "ScreenshotCopy":
                StartCapture("Copy");
                break;
            case "ScreenshotSave":
                StartCapture("Save");
                break;
            case "ScreenshotPin":
                StartCapture("Pin");
                break;
            case "ScreenshotScroll":
                StartCapture("Scroll");
                break;
            case "ScreenshotTranslate":
                StartCapture("Translate");
                break;
            case "ChoiceTranslate":
                _ = Dispatcher.InvokeAsync(DoSelectionTranslate);
                break;
            case "InputTranslate":
                _ = Dispatcher.InvokeAsync(DoInputTranslate);
                break;
            case "SilentOcr":
                StartCapture("Ocr"); // 框选后直接 OCR 出结果，不进标注工具栏
                break;
            case "OcrCopy":
                StartCapture("OcrCopy"); // 框选后直接 OCR 并把文字复制到剪贴板
                break;
        }
    }

    /// <summary>延时截图：先显示 3 秒倒计时，结束后再进入框选（Esc 取消）</summary>
    private async Task DelayScreenshotAsync()
    {
        if (_overlay != null || _countdownWindow != null) return;

        var cts = new CancellationTokenSource();
        _countdownCts = cts;
        var win = new CountdownWindow();
        _countdownWindow = win;
        UpdateKeyHookInstallState(); // 倒计时期间才安装全局 Esc 钩子
        try
        {
            win.ShowCentered();
            for (var i = 3; i >= 1; i--)
            {
                win.SetSeconds(i);
                await Task.Delay(1000, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            try { win.Close(); } catch { /* ignore */ }
            if (ReferenceEquals(_countdownWindow, win)) _countdownWindow = null;
            if (ReferenceEquals(_countdownCts, cts)) _countdownCts = null;
            UpdateKeyHookInstallState(); // 倒计时结束，若未在滚动长截图则卸载全局钩子
            cts.Dispose();
        }

        StartCapture();
    }

    /// <summary>
    /// 启动截图：显示遮罩。
    /// directAction 为空：框选后进入选区调整/标注工具栏；
    /// "Translate"：框选完直接 OCR → 翻译；"Ocr"：框选完直接 OCR 出结果（静默 OCR）。
    /// </summary>
    internal void StartCapture(string? directAction = null)
    {
        if (_overlay != null) return; // 已在截图中，防止重复触发

        // 关键：遮罩显示前抓整屏图。遮罩自身带 #80000000 暗化层，等 Window_Loaded 再抓
        // 会把暗化层一起截进去，导致贴图/翻译/复制/保存的图整体发灰变暗。
        System.Drawing.Bitmap? preCaptured = null;
        try
        {
            var vb = System.Windows.Forms.SystemInformation.VirtualScreen;
            preCaptured = ScreenCaptureService.CaptureRegion(vb.X, vb.Y, vb.Width, vb.Height);
        }
        catch
        {
            preCaptured?.Dispose();
            preCaptured = null;
        }

        _overlay = new CaptureOverlayWindow
        {
            DirectActionOnSelect = directAction,
            InitialForegroundWindow = Win32Api.GetForegroundWindow(), // 必须在遮罩抢焦点之前记录
            PreCapturedBitmap = preCaptured
        };
        _overlay.ActionRequested += OnCaptureAction;
        _overlay.ScrollCaptureRequested += OnScrollCaptureRequested;
        _overlay.Cancelled += (_, _) => { _overlay = null; };
        _overlay.Closed += (_, _) => { _overlay = null; };
        _overlay.Show();
        _overlay.Activate();
    }

    /// <summary>
    /// 滚动长截图（手动滚动模式）：隐藏遮罩 → 用户用滚轮自己滚动、后台持续拼接 → 左键或面板按钮结束。
    /// 期间显示选区外遮罩 + 角落实时预览面板（缩略图 + 复制/保存/贴图/完成/取消）。
    /// 按 Esc（全局键盘钩子）则取消并丢弃本次采集。
    /// </summary>
    private async void OnScrollCaptureRequested(object? sender, ScrollCaptureRequestEventArgs req)
    {
        if (sender is not CaptureOverlayWindow overlay || _scrollCapturing) return;
        _scrollCapturing = true;
        UpdateKeyHookInstallState(); // 滚动长截图期间才安装全局 Esc 钩子

        var region = req.PhysicalRegion;
        var target = ResolveScrollTarget(req.InitialForeground, region);
        ScrollLivePanel? panel = null;
        ScrollSelectionFrame? frame = null;
        var cts = new CancellationTokenSource();
        _scrollCts = cts;
        var control = new ScrollCaptureControl();
        var mouseHook = new GlobalMouseHook();
        mouseHook.LeftButtonDown += () => control.RequestFinish();
        // 点面板上的按钮时放行给按钮，不当作「左键结束」
        mouseHook.ShouldIgnoreClick = p => panel?.ContainsPoint(p) == true;

        string? action = null; // 面板按钮选择的结束动作；null 表示普通左键结束
        try
        {
            overlay.Hide();
            await Task.Delay(140); // 等遮罩真正从屏幕消失/系统重绘

            // 选区遮罩：选区外变暗、选区内镂空，边框画在选区外；不会被拍进长图。
            frame = new ScrollSelectionFrame();
            frame.ShowAround(region);

            // 角落实时预览面板：避开选区；缩略图 + 功能按钮。
            panel = new ScrollLivePanel();
            panel.ActionRequested += tag =>
            {
                if (tag == "Cancel") { cts.Cancel(); return; }
                action = tag;                 // Copy / Save / Pin / Finish
                control.RequestFinish();      // 结束采集，保留已拼接内容
            };
            panel.ShowAwayFrom(region);

            mouseHook.Install(); // 左键结束采集（该次点击会被吞掉，不误触被截窗口）

            var progress = new Progress<ScrollCaptureProgress>(p =>
            {
                panel?.SetStatus(p.Message, p.Frames, p.TotalHeight);
                panel?.UpdateThumbnail(p.Thumbnail);
            });
            var result = await ScrollCaptureService.CaptureAsync(region, target, cts.Token, control, progress);

            // 长截图同样记入最近截图历史（P0-4）
            try { CaptureHistoryService.Add(result.Image); } catch { /* 历史记录失败忽略 */ }

            try { panel?.Close(); } catch { /* ignore */ }
            try { frame?.Close(); } catch { /* ignore */ }
            try { overlay.CloseExternal(); } catch { /* ignore */ }
            _overlay = null;

            // 按面板选择执行动作；Finish 或普通左键结束都弹出功能齐全的长图预览窗
            switch (action)
            {
                case "Copy":
                    try
                    {
                        var copyResult = ClipboardHelper.SetImage(result.Image);
                        if (!copyResult.Success)
                            System.Windows.MessageBox.Show(copyResult.FriendlyMessage, "锐截",
                                MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    catch (Exception ex)
                    {
                        System.Windows.MessageBox.Show("复制到剪贴板失败：" + ex.Message, "锐截",
                            MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    finally
                    {
                        result.Image.Dispose();
                    }
                    break;
                case "Save":
                    SaveLongImage(result.Image);
                    break;
                case "Pin":
                    _pinManager?.Create(result.Image, _config?.PinOpacity ?? 0.9);
                    break;
                default:
                    var preview = new LongScreenshotPreviewWindow(result.Image, result.Frames, result.Message);
                    preview.Show();
                    preview.Activate();
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            try { panel?.Close(); } catch { /* ignore */ }
            try { overlay.CloseExternal(); } catch { /* ignore */ }
            _overlay = null;
        }
        catch (Exception ex)
        {
            try { panel?.Close(); } catch { /* ignore */ }
            try { overlay.CloseExternal(); } catch { /* ignore */ }
            _overlay = null;
            System.Windows.MessageBox.Show("滚动长截图失败：" + ex.Message, "锐截 SharpCapture",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            try { frame?.Close(); } catch { /* ignore */ }
            mouseHook.Dispose();
            if (ReferenceEquals(_scrollCts, cts)) _scrollCts = null;
            cts.Dispose();
            _scrollCapturing = false;
            UpdateKeyHookInstallState(); // 滚动长截图结束，若未在倒计时则卸载全局钩子
        }
    }

    /// <summary>把长图保存为文件（保存格式按设置，取消时仍释放位图）</summary>
    private static void SaveLongImage(System.Drawing.Bitmap bitmap)
    {
        try
        {
            var format = AppState.Config?.SaveFormat;
            var ext = CaptureExport.GetExtension(format);
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = CaptureExport.GetDialogFilter(format),
                FileName = $"SharpCapture_Long_{DateTime.Now:yyyyMMdd_HHmmss}{ext}"
            };
            if (dlg.ShowDialog() == true)
                CaptureExport.Save(bitmap, dlg.FileName, format);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("保存失败：" + ex.Message, "锐截",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            try { bitmap.Dispose(); } catch { /* ignore */ }
        }
    }

    /// <summary>滚动目标窗口：优先选区中心命中的顶层窗口，取不到再用热键前的前台窗口</summary>
    private static IntPtr ResolveScrollTarget(IntPtr initialForeground, System.Drawing.Rectangle region)
    {
        var cx = region.X + region.Width / 2;
        var cy = region.Y + region.Height / 2;
        if (WindowDetector.TryGetWindowHandleAt(cx, cy, out var hwnd) && hwnd != IntPtr.Zero)
            return hwnd;
        return initialForeground;
    }

    /// <summary>工具栏操作分发：贴图/翻译/复制/保存</summary>
    private void OnCaptureAction(object? sender, CaptureActionEventArgs args)
    {
        // 记录到最近截图历史（P0-4），失败不影响主流程
        try { CaptureHistoryService.Add(args.Image); } catch { /* 历史记录失败忽略 */ }
        switch (args.Action)
        {
            case "Pin":
                _pinManager?.Create(args.Image, _config?.PinOpacity ?? 0.9, args.PhysicalRegion);
                break;
            case "Translate":
                // 截图翻译：OCR → 翻译 → 浮窗（后台执行）
                var bitmap = args.Image;
                _ = Dispatcher.InvokeAsync(async () => await RunImageTranslateAsync(bitmap));
                break;
            case "Ocr":
                // 文字识别：只做 OCR，不翻译，结果显示在识别结果窗
                var ocrBitmap = args.Image;
                _ = Dispatcher.InvokeAsync(async () => await RunImageOcrAsync(ocrBitmap));
                break;
            case "OcrCopy":
                // 文字识别后复制：识别完把文字写入剪贴板，同时弹出结果窗方便查看/修改
                var ocrCopyBitmap = args.Image;
                _ = Dispatcher.InvokeAsync(async () => await RunImageOcrAsync(ocrCopyBitmap, copyToClipboard: true));
                break;
            default:
                args.Image.Dispose();
                break;
        }
        _overlay = null;
        UpdateKeyHookInstallState(); // 新建贴图后（穿透模式）按需保持 Ctrl 监听
    }

    // ==================== 翻译主流程 ====================

    /// <summary>开始一次新的翻译：取消上一次仍在进行的翻译任务，返回本次的取消源（任务结束时须调用 EndTranslation）</summary>
    private CancellationTokenSource BeginTranslation()
    {
        CancelActiveTranslation();
        var cts = new CancellationTokenSource();
        _translateCts = cts;
        return cts;
    }

    /// <summary>取消当前在途翻译（不在这里 Dispose：由该任务自己的 finally 释放，避免在途代码访问已释放的 CTS）</summary>
    private void CancelActiveTranslation()
    {
        var old = _translateCts;
        if (old == null) return;
        _translateCts = null;
        try { old.Cancel(); } catch { /* 已取消/已释放 */ }
    }

    /// <summary>结束一次翻译：清空当前引用并释放取消源（无论成功/失败/取消）</summary>
    private void EndTranslation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_translateCts, cts)) _translateCts = null;
        try { cts.Dispose(); } catch { /* ignore */ }
    }

    /// <summary>截图翻译：先确保模型就绪，再异步 OCR+翻译，结果显示在浮窗</summary>
    private async Task RunImageTranslateAsync(System.Drawing.Bitmap bitmap)
    {
        // 关键：先检查模型，通过后才建翻译窗。否则 Topmost 翻译窗会挡住设置窗。
        if (!await EnsureModelReadyAsync())
        {
            bitmap.Dispose();
            return;
        }

        var window = CreateTranslateWindow();
        window.SetStatus("准备中…");
        var cts = BeginTranslation();

        try
        {
            var progress = new Progress<string>(s => window.SetStatus(s));
            var itemProgress = new Progress<EngineTranslationItem>(item => window.UpdateCard(item));
            var sourceProgress = new Progress<string>(s => window.SetSourceTextOnly(s));
            var workflow = GetWorkflow();
            window.PrepareCards(TranslateWorkflow.GetEngineInfos());
            var result = await workflow.TranslateImageAllEnginesAsync(bitmap,
                _config?.SourceLanguage ?? "auto", _config?.TargetLanguage ?? "zh-CN",
                itemProgress, progress, sourceProgress, cts.Token);

            if (result.NoTextFound)
                window.SetNoTextFound(workflow.HasChineseModel
                    ? null
                    : "提示：当前为英文识别器，识别中文需先在「设置 → 文字识别（OCR）」下载中文模型。");
            else
            {
                window.SetStatus("翻译完成");
                window.RecordHistory(); // 记录翻译历史（P0-1）
                if (!workflow.HasChineseModel)
                    window.SetStatus("提示：当前为英文识别器，识别中文需下载中文模型");
            }
        }
        catch (OperationCanceledException)
        {
            window.SetStatus("已取消");
        }
        catch (Exception ex)
        {
            window.SetError(ex.Message);
        }
        finally
        {
            // 无论成功/失败/取消都释放原始截图位图，避免成功路径泄漏 GDI+ Bitmap
            bitmap.Dispose();
            EndTranslation(cts);
        }
    }

    /// <summary>文字识别：只做 OCR（不翻译），识别结果弹在文字识别结果窗；copyToClipboard=true 时识别完自动复制到剪贴板</summary>
    private async Task RunImageOcrAsync(System.Drawing.Bitmap bitmap, bool copyToClipboard = false)
    {
        try
        {
            // 未安装中文 OCR 模型：提示并打开设置模型页（不强制下载，用户点「下载中文 OCR 模型」即可）
            if (!new OcrModelDownloadService().IsReady())
            {
                System.Windows.MessageBox.Show(
                    "还没有安装中文 OCR 识别模型（约 16MB）。\n\n请在接下来的「设置 → 文字识别（OCR）」页点击「下载中文 OCR 模型」，下载完成后关闭设置即可继续识别。",
                    "文字识别", MessageBoxButton.OK, MessageBoxImage.Information);
                var settings = OpenSettings(openPageKey: "ocr");
                settings.ShowDialog();
                if (settings.ModelChanged) InvalidateWorkflow();
                if (!new OcrModelDownloadService().IsReady())
                {
                    bitmap.Dispose();
                    return;
                }
            }

            var window = new OcrResultWindow();
            window.TranslateRequested += text =>
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    window.Close();
                    await RunTextTranslateAsync(text);
                });
            window.Show();
            window.Activate();

            try
            {
                window.SetStatus("正在识别图中文字…");
                var workflow = GetWorkflow();
                var result = await workflow.RecognizeImageAsync(bitmap);
                if (string.IsNullOrWhiteSpace(result.Text))
                {
                    window.SetStatus("未识别到文字");
                    window.SetText(string.Empty);
                    window.SetHint("试试框选更清晰、对比度更高的文字区域");
                }
                else
                {
                    window.SetText(result.Text);
                    // 记录 OCR 历史（P0-1），失败不影响识别结果
                    try
                    {
                        HistoryService.Add("ocr", result.Text, string.Empty, "OCR",
                            _config?.OcrLanguage ?? "ch", _config?.TargetLanguage ?? "zh-CN");
                    }
                    catch { /* 历史记录失败忽略 */ }
                    if (copyToClipboard)
                    {
                        try
                        {
                            var copyResult = ClipboardHelper.SetText(result.Text);
                            window.SetStatus(result.HasChineseModel
                                ? $"识别完成 · {result.Text.Length} 字{(copyResult.Success ? " · 已复制到剪贴板" : "")}"
                                : "识别完成（当前为英文识别器）" + (copyResult.Success ? " · 已复制到剪贴板" : ""));
                            if (!copyResult.Success)
                                window.SetHint(copyResult.FriendlyMessage);
                        }
                        catch (Exception copyEx)
                        {
                            window.SetStatus(result.HasChineseModel
                                ? $"识别完成 · {result.Text.Length} 字"
                                : "识别完成（当前为英文识别器）");
                            window.SetHint("复制到剪贴板失败：" + copyEx.Message);
                        }
                    }
                    else
                    {
                        window.SetStatus(result.HasChineseModel
                            ? $"识别完成 · {result.Text.Length} 字"
                            : "识别完成（当前为英文识别器）");
                    }
                    if (!result.HasChineseModel)
                        window.SetHint("仅英文识别器，识别中文请在设置下载中文 OCR 模型");
                }
            }
            catch (OperationCanceledException)
            {
                window.SetStatus("已取消");
            }
            catch (Exception ex)
            {
                window.SetStatus("识别失败");
                window.SetText("识别失败：" + ex.Message);
                window.SetHint("可关闭窗口后重试");
            }
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    /// <summary>创建翻译浮窗：单窗口策略，先关闭已有浮窗，避免多开堆积</summary>
    private TranslateWindow CreateTranslateWindow()
    {
        CancelActiveTranslation(); // 关闭旧窗口前先取消其仍在进行的翻译任务
        foreach (var old in _translateWindows.ToArray())
        {
            try { old.Close(); } catch { /* ignore */ }
        }
        _translateWindows.Clear();

        var config = _config ?? AppConfig.CreateDefault();
        var window = new TranslateWindow(config);
        _translateWindows.Add(window);
        window.Closed += (_, _) => _translateWindows.Remove(window);
        // 用户在翻译窗里手动修改原文后，点「翻译」或按 Enter 重新翻译
        window.RetranslateRequested += text =>
            _ = Dispatcher.InvokeAsync(async () => await RetranslateInWindowAsync(window, text));
        window.Show();
        window.Activate();
        return window;
    }

    /// <summary>用翻译窗当前（可能已手动修改的）原文重新翻译，结果回填到同一窗口</summary>
    private async Task RetranslateInWindowAsync(TranslateWindow window, string text)
    {
        CancellationTokenSource? cts = null;
        try
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                window.SetHint("请先输入要翻译的原文");
                return;
            }
            if (!await EnsureModelReadyAsync(needOcr: false))
            {
                window.SetHint("翻译模型未就绪，无法翻译");
                return;
            }

            window.SetTranslating();
            cts = BeginTranslation();
            var progress = new Progress<string>(s => window.SetStatus(s));
            var itemProgress = new Progress<EngineTranslationItem>(item => window.UpdateCard(item));
            var workflow = GetWorkflow();
            window.PrepareCards(TranslateWorkflow.GetEngineInfos());
            await workflow.TranslateTextAllEnginesAsync(text,
                window.SourceLanguageCode, window.TargetLanguageCode, itemProgress, progress, cts.Token);
            window.SetStatus("翻译完成");
            window.RecordHistory(); // 记录翻译历史（P0-1）
        }
        catch (OperationCanceledException)
        {
            window.SetHint("已取消");
        }
        catch (Exception ex)
        {
            window.SetError(ex.Message);
        }
        finally
        {
            if (cts != null) EndTranslation(cts);
        }
    }

    /// <summary>划词翻译：取选中文本 → 翻译 → 浮窗</summary>
    private async Task DoSelectionTranslate()
    {
        if (_isTakingSelection) return;
        _isTakingSelection = true;

        try
        {
            // 热键是系统级 RegisterHotKey，原应用始终保有焦点，只需短暂等待修饰键松开即可取词
            await Task.Delay(30);
            var selected = await SelectionTextService.GetSelectedTextAsync();
            if (string.IsNullOrWhiteSpace(selected))
            {
                System.Windows.MessageBox.Show("没有取到选中文本。请先用鼠标选中文字，再按 Alt+E。",
                    "划词翻译", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            await RunTextTranslateAsync(selected);
        }
        finally
        {
            _isTakingSelection = false;
        }
    }

    /// <summary>输入翻译：弹输入框 → 翻译 → 浮窗（简化版：用 InputDialog）</summary>
    private async Task DoInputTranslate()
    {
        var dialog = new Views.InputTextWindow();
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.InputText)) return;
        await RunTextTranslateAsync(dialog.InputText);
    }

    /// <summary>纯文本翻译公共流程</summary>
    private async Task RunTextTranslateAsync(string text)
    {
        // 关键：先检查模型，通过后才建翻译窗，避免 Topmost 翻译窗挡住设置窗
        // 纯文本翻译不需要 OCR 模型
        if (!await EnsureModelReadyAsync(needOcr: false)) return;

        var window = CreateTranslateWindow();
        window.SetStatus("准备中…");
        var cts = BeginTranslation();

        try
        {
            var progress = new Progress<string>(s => window.SetStatus(s));
            var itemProgress = new Progress<EngineTranslationItem>(item => window.UpdateCard(item));
            var workflow = GetWorkflow();
            window.PrepareCards(TranslateWorkflow.GetEngineInfos());
            window.SetSourceTextOnly(text); // 原文已知，先显示再翻译
            await workflow.TranslateTextAllEnginesAsync(text,
                _config?.SourceLanguage ?? "auto", _config?.TargetLanguage ?? "zh-CN",
                itemProgress, progress, cts.Token);
            window.SetStatus("翻译完成");
            window.RecordHistory(); // 记录翻译历史（P0-1）
        }
        catch (OperationCanceledException)
        {
            window.SetStatus("已取消");
        }
        catch (Exception ex)
        {
            window.SetError(ex.Message);
        }
        finally
        {
            EndTranslation(cts);
        }
    }

    private TranslateWorkflow GetWorkflow()
    {
        return _workflow ??= new TranslateWorkflow(
            _config?.OcrLanguage ?? "ch",
            _config?.OcrRecModel ?? OcrModelDownloadService.ModelKeyMobile);
    }

    /// <summary>供贴图窗识别图中文字并叠加可选文本层（与翻译共用同一个 OCR 实例与锁）</summary>
    internal Task<IReadOnlyList<SharpCapture.Services.OcrTextLine>> RecognizeImageLinesAsync(
        System.Drawing.Bitmap bitmap) => GetWorkflow().RecognizeLinesAsync(bitmap);

    /// <summary>
    /// 首次翻译前检查所需模型。多引擎模式下：
    /// - 只要有一个引擎就绪即可翻译（在线引擎免模型；OpenAI 兼容需填 Key）；
    /// - 截图翻译额外需要本地 OCR 模型（读图），纯文本翻译不需要。
    /// 若截图翻译缺 OCR 模型，打开设置模型页自动下载；翻译引擎全未就绪时给出明确提示。
    /// </summary>
    private Task<bool> EnsureModelReadyAsync(bool needOcr = true)
    {
        // 截图翻译必须先有 OCR 模型才能读图；缺则打开设置下载
        if (needOcr && !new OcrModelDownloadService().IsReady())
        {
            try
            {
                var window = OpenSettings(openPageKey: "ocr", autoDownload: true);
                window.ShowDialog();
                if (window.ModelChanged) InvalidateWorkflow();
                if (!new OcrModelDownloadService().IsReady())
                {
                    System.Windows.MessageBox.Show(
                        "还没有安装中文 OCR 识别模型，无法识别截图中的文字。\n\n请在「设置 → 文字识别（OCR）」页下载中文 OCR 模型后再试。",
                        "锐截 SharpCapture", MessageBoxButton.OK, MessageBoxImage.Information);
                    return Task.FromResult(false);
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show("打开设置失败：" + ex.Message, "锐截 SharpCapture",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return Task.FromResult(false);
            }
        }

        // 至少一个翻译引擎就绪即可（在线免模型；OpenAI 兼容需配置）
        var anyReady = TranslateWorkflow.GetEngineInfos().Any(e => e.IsReady);
        if (!anyReady)
        {
            System.Windows.MessageBox.Show(
                "当前没有可用的翻译引擎。\n\n请在「设置 → 翻译引擎」页下载本地模型，或填写在线接口配置。",
                "锐截 SharpCapture", MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.FromResult(false);
        }
        return Task.FromResult(true);
    }

    /// <summary>释放当前翻译流程（含 OCR 与翻译引擎），下次翻译会按最新模型重新加载</summary>
    private void InvalidateWorkflow()
    {
        if (_workflow == null) return;
        var old = _workflow;
        _workflow = null;
        _ = old.DisposeAsync();
        NotifyOcrModelStateChanged();
    }

    /// <summary>打开设置窗口。onSaved 回调在用户保存时重新注册热键，即时生效。</summary>
    private SettingsWindow OpenSettings(bool openModelPage = false, bool autoDownload = false,
        bool openAboutPage = false, bool autoCheckUpdate = false,
        string? openPageKey = null, string? openAnchor = null)
    {
        SettingsWindow? window = null;
        window = new SettingsWindow(
            _config ?? AppConfig.CreateDefault(),
            onSaved: () =>
            {
                // 保存即时生效：热键重注册
                if (_config != null && _hotkeyService != null)
                    _hotkeyService.ReRegisterAll(_config.Hotkeys);
                if (_config != null)
                {
                    // 托盘图标显示开关即时生效（关闭托盘后仍可通过主窗口或重新启动恢复）
                    if (_config.ShowTrayIcon && _tray == null)
                    {
                        _tray = new TrayService(_config.Hotkeys);
                        _tray.MenuClicked += OnTrayMenuClicked;
                    }
                    else if (!_config.ShowTrayIcon && _tray != null)
                    {
                        try { _tray.Dispose(); } catch { /* ignore */ }
                        _tray = null;
                    }
                    _tray?.UpdateHotkeyLabels(_config.Hotkeys);

                    // 贴图点击穿透模式即时生效（P0-6）并按需保持 Ctrl 监听
                    if (_pinManager != null)
                    {
                        _pinManager.ClickThrough = _config.PinClickThrough;
                        _pinManager.ApplyClickThroughMode(_config.PinClickThrough);
                    }
                    UpdateKeyHookInstallState();
                    // URL 协议注册状态与设置同步（P0-8）
                    try { ProtocolService.SetRegistered(_config.RegisterUrlProtocol); } catch { /* 注册失败忽略 */ }
                }

                // 切换/替换过模型或识别语言：释放旧引擎，下次翻译用新模型重新加载
                if (window?.ModelChanged == true)
                    InvalidateWorkflow();
            },
            openModelPage: openModelPage,
            autoDownload: autoDownload,
            openAboutPage: openAboutPage,
            autoCheckUpdate: autoCheckUpdate,
            openPageKey: openPageKey,
            openAnchor: openAnchor);
        // 不设 Owner：MainWindow 隐藏，设为 Owner 会导致对话框不显示或被压在后面。
        // 设置窗口不置顶（Topmost=False），避免按热键测试时挡住截图遮罩；ShowDialog 打开时会自动激活。
        return window;
    }

    /// <summary>供主窗口按钮等外部入口打开设置指定页（支持 help#锚点）</summary>
    public void OpenSettingsPage(string pageKey, string? anchor = null)
    {
        try
        {
            OpenSettings(openPageKey: pageKey, openAnchor: anchor).ShowDialog();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("打开窗口失败：" + ex.Message, "锐截 SharpCapture",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnHotkeyConflict(string message)
    {
        System.Windows.MessageBox.Show(message, "热键冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnTrayMenuClicked(string action)
    {
        // 固定区域截图（P0-3）
        if (action.StartsWith("Region:", StringComparison.Ordinal))
        {
            var id = action["Region:".Length..];
            var preset = _config?.CaptureRegions.FirstOrDefault(p => p.Id == id);
            if (preset != null) StartPresetCapture(preset);
            return;
        }
        // 最近截图（P0-4）：HistoryCopy:xxx / HistoryPin:xxx / HistoryOcr:xxx / HistoryDelete:xxx
        if (action.StartsWith("History", StringComparison.Ordinal) && action.Contains(':'))
        {
            HandleHistoryAction(action);
            return;
        }

        switch (action)
        {
            case "SettingsRegions":
                _ = Dispatcher.InvokeAsync(() =>
                {
                    try { OpenSettings(openPageKey: "advanced", openAnchor: "regions").ShowDialog(); }
                    catch (Exception ex)
                    {
                        System.Windows.MessageBox.Show("打开设置失败：" + ex.Message, "锐截 SharpCapture",
                            MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                });
                break;
            case "ClosePins":
                _pinManager?.CloseAll();
                break;
            case "OpenCaptureHistoryDir":
                OpenDirectory(CaptureHistoryService.GetHistoryDirectory());
                break;
            case "ClearCaptureHistory":
                CaptureHistoryService.Clear();
                break;
            case "Screenshot":
                StartCapture();
                break;
            case "ScreenshotTranslate":
                StartCapture("Translate");
                break;
            case "ScreenshotOcr":
                StartCapture("Ocr");
                break;
            case "ChoiceTranslate":
                _ = Dispatcher.InvokeAsync(DoSelectionTranslate);
                break;
            case "InputTranslate":
                _ = Dispatcher.InvokeAsync(DoInputTranslate);
                break;
            case "ShowMain":
                MainWindow?.Show();
                break;
            case "Settings":
                _ = Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        OpenSettings().ShowDialog();
                    }
                    catch (Exception ex)
                    {
                        System.Windows.MessageBox.Show("打开设置失败：" + ex.Message, "锐截 SharpCapture",
                            MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                });
                break;
            case "Help":
                _ = Dispatcher.InvokeAsync(() => OpenSettingsPage("help", "quick-start"));
                break;
            case "CheckUpdate":
                _ = Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        OpenSettings(openAboutPage: true, autoCheckUpdate: true).ShowDialog();
                    }
                    catch (Exception ex)
                    {
                        System.Windows.MessageBox.Show("打开更新页失败：" + ex.Message, "锐截 SharpCapture",
                            MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                });
                break;
            case "Exit":
                Shutdown();
                break;
        }
    }

    /// <summary>托盘「最近截图」子菜单动作：复制 / 贴图 / 识别 / 删除（P0-4）</summary>
    private void HandleHistoryAction(string action)
    {
        var sep = action.IndexOf(':');
        if (sep < 0) return;
        var kind = action[..sep];
        var id = action[(sep + 1)..];
        if (kind == "HistoryDelete")
        {
            CaptureHistoryService.Delete(id);
            return;
        }
        var item = CaptureHistoryService.LoadAll().FirstOrDefault(i => i.Id == id);
        if (item == null) return;
        var bitmap = CaptureHistoryService.LoadImage(item);
        if (bitmap == null)
        {
            System.Windows.MessageBox.Show("这张历史截图文件已被删除。", "锐截 SharpCapture",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        switch (kind)
        {
            case "HistoryCopy":
                try
                {
                    var r = ClipboardHelper.SetImage(bitmap);
                    if (!r.Success)
                        System.Windows.MessageBox.Show(r.FriendlyMessage, "锐截 SharpCapture",
                            MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show("复制失败：" + ex.Message, "锐截 SharpCapture",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally { bitmap.Dispose(); }
                break;
            case "HistoryPin":
                _pinManager?.Create(bitmap, _config?.PinOpacity ?? 0.9);
                break;
            case "HistoryOcr":
                _ = Dispatcher.InvokeAsync(async () => await RunImageOcrAsync(bitmap));
                break;
            default:
                bitmap.Dispose();
                break;
        }
    }

    /// <summary>在资源管理器中打开目录（不存在则先创建），失败忽略</summary>
    private static void OpenDirectory(string dir)
    {
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch { /* 打开目录失败忽略 */ }
    }

    /// <summary>把未处理异常写入日志（%APPDATA%\SharpCapture\error.log），便于事后排查</summary>
    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SharpCapture");
            System.IO.Directory.CreateDirectory(dir);
            var logPath = System.IO.Path.Combine(dir, "error.log");
            // 日志超过 1MB 时轮转为 error.log.old，避免长期运行无限增长
            try
            {
                if (System.IO.File.Exists(logPath) && new System.IO.FileInfo(logPath).Length > 1024 * 1024)
                    System.IO.File.Move(logPath, logPath + ".old", overwrite: true);
            }
            catch { /* 轮转失败不影响本次写入 */ }
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}\n\n";
            System.IO.File.AppendAllText(logPath, line);
        }
        catch { /* 日志失败不能再抛异常 */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 注意：OnExit 不能声明为 async void 再 await —— 方法在 await 处返回后进程就结束了，
        // 后续清理可能发生在 CLR 关闭阶段引发异常。这里同步清理，重活异步释放即可。
        try { _hotkeyService?.Dispose(); } catch { }
        try { _keyboardHook?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _pinManager?.CloseAll(); } catch { }
        try { CancelActiveTranslation(); } catch { }
        if (_workflow != null)
        {
            try { _ = _workflow.DisposeAsync(); } catch { }
        }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}

/// <summary>OCR 模型状态快照，供设置页展示当前使用的识别模型与各模型下载状态</summary>
public sealed record OcrModelStatus(
    string DisplayName,
    string FileName,
    bool IsLoaded,
    bool V6Downloaded,
    bool ServerDownloaded,
    bool IsChineseLanguage);

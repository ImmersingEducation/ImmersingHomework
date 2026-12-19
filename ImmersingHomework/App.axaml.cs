using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Abstractions;
using ImmersingHomework.DependencyInjection;
using ImmersingHomework.Enums;
using ImmersingHomework.Helper;
using ImmersingHomework.Models;
using ImmersingHomework.Views;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace ImmersingHomework;

public partial class App : Application
{
    private readonly ILogger _logger = Log.ForContext<App>();
    private WelcomeWindow? _welcomeWindow;
    private MainWindow? _mainWindow;
    private FloatingButtonWindow? _floatingButtonWindow;
    private SettingsWindow? _settingsWindow;
    private IClassicDesktopStyleApplicationLifetime? _desktopLifetime;
    private TrayIcon? _trayIcon;

    /// <summary>
    /// 异常处理动作是否正在进行。退出/重启会终止进程，异常窗口则一直挂到用户关掉为止，
    /// 期间再来的异常只需记录日志，避免重复退出或弹出一堆窗口。
    /// </summary>
    private bool _isHandlingFatalException;

    private ServiceProvider? _services;

    /// <summary>
    /// 应用级依赖注入容器，在 <see cref="OnFrameworkInitializationCompleted"/> 中构建。
    /// 常规代码一律通过构造函数获取服务；此属性仅供容器自身所在的位置（创建主窗口、设置窗口等）使用。
    /// </summary>
    public IServiceProvider Services =>
        _services ?? throw new InvalidOperationException("依赖注入容器尚未构建。");

    /// <summary>
    /// 主界面是否以桌面驻留模式运行。模式只在启动时读取并在运行期间固定，
    /// 设置界面修改后必须重启才会生效，避免运行中的窗口状态与设置不一致。
    /// </summary>
    private bool IsDesktopResident { get; set; }

    /// <summary>上一次最小化触发的延迟隐藏令牌，用于取消被恢复主界面取代的隐藏操作。</summary>
    private int _minimizeHideGeneration;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // Avalonia 12 与 FluentAvalonia 的标题栏命中测试不兼容，Windows 下补一个 WndProc 修复。
        WindowsTitleBarDrag.Register();

        // 设置全局默认字体
        var harmonyFont = new FontFamily("avares://ImmersingHomework/Assets/Fonts/HarmonyOS_SansSC_Regular.ttf#HarmonyOS Sans SC");
        Resources["ContentControlThemeFontFamily"] = harmonyFont;
        Resources["FontFamily"] = harmonyFont;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        _logger.Information("应用框架初始化完成");

        RegisterGlobalExceptionHandlers();

        // 按 Avalonia 官方推荐的方式构建依赖注入容器：集中注册、构造函数注入
        _services = BuildServiceProvider();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktopLifetime = desktop;

            if (!Program.IsSingleInstance)
            {
                _logger.Warning("检测到已有实例运行，显示多实例提示窗口");
                desktop.MainWindow = new InstanceAlreadyRunningWindow();
                desktop.MainWindow.Show();
                base.OnFrameworkInitializationCompleted();
                return;
            }
        }

        // AppSettings 自带读盘与自动保存，这里提前触发一次懒加载，让后续逻辑可以直接读 Instance
        _ = AppSettings.Instance;
        _logger.Information("应用设置已就绪");

        // 桌面驻留模式只支持 Windows；非 Windows 即使读到该配置也回退到全屏。
        IsDesktopResident = AppSettings.Instance.MainViewMode.Value == MainViewMode.DesktopResident &&
                            AppSettings.IsDesktopResidentSupported;

        ApplyThemeMode();
        SubscribeToThemeModeChanges();

        ApplyThemeAccentColor();
        SubscribeToThemeAccentColorChanges();

        var classIslandService = Services.GetRequiredService<IClassIslandService>();
        if (AppSettings.Instance.EnableClassIslandIPCService.Value)
        {
            _logger.Information("ClassIsland 联动已启用，初始化 ClassIsland 服务");
            classIslandService.Initialize();
        }
        
        if (_desktopLifetime != null)
        {
            var platformService = Services.GetRequiredService<IPlatformService>();

            // 应用的真实“主窗口”是浮窗：它常驻、不随主界面关闭而关闭，且用户关不掉。
            // 默认的 OnLastWindowClose 会在主界面关闭后直接退出（等于误关整个程序），
            // 而 OnMainWindowClose 会被用户直接从任务栏关掉主界面触发。
            // 因此只在显式调用 Shutdown（托盘菜单「退出」、异常窗口「退出」）时退出。
            _desktopLifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 退出前补一次落盘，避免防抖窗口内的改动随进程一起消失
            _desktopLifetime.ShutdownRequested += (_, _) =>
            {
                AppSettings.Instance.Save();

                // 正常退出不该留下崩溃记录，否则下次崩溃会凭空多算一次而误判成重启循环。
                // 崩溃触发的重启同样会走到这里，用 _isHandlingFatalException 区分。
                if (!_isHandlingFatalException)
                    CrashGuard.Reset();
            };

            // 存活够久即认为本次启动成功，清空崩溃计数，让后续偶发崩溃仍能自动重启
            DispatcherTimer.RunOnce(CrashGuard.Reset, CrashGuard.StableRunTime);

            // 应用当前的开机自启动设置
            ApplyLaunchAtStartupSetting(platformService);
            // 订阅设置变更事件
            SubscribeToLaunchAtStartupChanges(platformService);

            // 应用当前的 URL 协议注册设置
            ApplyUrlSchemaRegisteredSetting(platformService);
            // 订阅设置变更事件
            SubscribeToUrlSchemaRegisteredChanges(platformService);

            if (!AppSettings.Instance.FirstLaunch)
            {
                CreateMainWindows();

                SetupTrayIcon();

                // 桌面驻留模式主界面本身就是常驻窗口，启动后直接显示；
                // 全屏模式保持原有逻辑，仅在需要时按联动设置唤起。
                if (IsDesktopResident)
                {
                    _logger.Information("桌面驻留模式，启动时显示主界面");
                    ShowMainWindow();
                }
                else if (AppSettings.Instance.EnableClassIslandIPCService.Value &&
                         classIslandService.IsCurrentTimeBeforeFirstClass() &&
                         AppSettings.Instance.ShowHomeworkBeforeFirstClassNextDay.Value)
                {
                    _logger.Information("当前时间在第一节课前，显示主界面");
                    ShowMainWindow();
                }
            }
            else
            {
                _welcomeWindow = new WelcomeWindow();
                _desktopLifetime.MainWindow = _welcomeWindow;
                _welcomeWindow.Show();
            }

            if (!AppSettings.Instance.FirstLaunch)
            {
                _logger.Information("启动时自动检查更新");
                _ = StartupUpdateCheckAsync(Services.GetRequiredService<IUpdateService>(), platformService);
            }

            SetupUrlSchemeHandling();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>集中注册所有服务并构建容器，具体注册见 <see cref="ServiceCollectionExtensions"/>。</summary>
    private static ServiceProvider BuildServiceProvider()
    {
        var collection = new ServiceCollection();
        collection.AddImmersingHomeworkServices();
        return collection.BuildServiceProvider();
    }

    private void RegisterGlobalExceptionHandlers()
    {
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString());
            _logger.Fatal(ex, "未处理的异常 (AppDomain)");
            HandleExceptionWithTeachingSecurity(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            _logger.Error(e.Exception, "未观察的任务异常");
            HandleExceptionWithTeachingSecurity(e.Exception);
        };
    }

    private void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        _logger.Fatal(e.Exception, "未处理的异常 (UI 线程)");
        HandleExceptionWithTeachingSecurity(e.Exception);
    }

    private void HandleExceptionWithTeachingSecurity(Exception ex)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => HandleExceptionWithTeachingSecurity(ex));
            return;
        }

        // 退出、重启与弹窗都会再次经过这里（例如 Shutdown 期间 Save() 失败），先挡住重入
        if (_isHandlingFatalException)
            return;
        _isHandlingFatalException = true;

        var mode = ReadTeachingSecurityMode();

        _logger.Fatal("未处理的异常，按教学安全模式 {Mode} 处理", mode);

        switch (mode)
        {
            case TeachingSecurityMode.AutoExit:
                ExitApplication();
                break;
            case TeachingSecurityMode.AutoRestart:
                RestartAfterCrash(ex);
                break;
            default:
                ShowExceptionWindow(ex);
                break;
        }
    }

    /// <summary>
    /// 读取教学安全模式。异常处理器本身不该再抛异常，因此设置文件损坏时降级为显示提醒而不是重启。
    /// 非法枚举值（如手改过的 Settings.json）同样降级，让 switch 不必保留会屏蔽编译警告的 default 分支。
    /// </summary>
    private TeachingSecurityMode ReadTeachingSecurityMode()
    {
        try
        {
            var mode = AppSettings.Instance.TeachingSecurityMode.Value;
            if (!Enum.IsDefined(mode))
            {
                _logger.Warning("未知的教学安全模式: {Mode}", (int)mode);
                mode = TeachingSecurityMode.ShowNotification;
            }

            // 已经陷入自动重启的循环说明重启治不好这个崩溃，再转下去用户只会看到应用反复闪退
            if (mode == TeachingSecurityMode.AutoRestart && CrashGuard.IsCrashLoopDetected())
            {
                _logger.Warning("已连续崩溃 {Count} 次，本次不再自动重启，改为显示异常窗口", CrashGuard.RecentCrashCount);
                mode = TeachingSecurityMode.ShowNotification;
            }

            return mode;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "读取教学安全模式失败，降级为显示提醒");
            return TeachingSecurityMode.ShowNotification;
        }
    }

    /// <summary>
    /// 崩溃后重启：先落一次崩溃计数，再走正常重启。
    /// 计数用于下次启动判断是否已陷入循环，因此拿不到重启入口时不能记 —— 否则会把“根本没能重启”算成一次崩溃循环。
    /// </summary>
    private void RestartAfterCrash(Exception ex)
    {
        if (string.IsNullOrEmpty(LauncherContext.ResolveRestartEntryPoint()))
        {
            _logger.Warning("无法确定重启入口，改为显示异常窗口");
            _isHandlingFatalException = false;
            ShowExceptionWindow(ex);
            return;
        }

        CrashGuard.RecordCrash();
        RestartApplication();
    }

    private void ShowExceptionWindow(Exception ex)
    {
        try
        {
            var window = new ExceptionWindow(ex.ToString())
            {
                // 主窗口是全屏的，不居中就容易藏在后面；这里不能用 CenterOwner，因为 MainWindow 是浮窗
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };

            // 窗口关闭即视为本次处理结束，下一次异常仍可再次提醒
            window.Closed += (_, _) => _isHandlingFatalException = false;

            window.Show();
        }
        catch (Exception windowEx)
        {
            _isHandlingFatalException = false;
            _logger.Error(windowEx, "显示异常窗口失败");
        }
    }

    private void ApplyLaunchAtStartupSetting(IPlatformService platformService)
    {
        _logger.Information("应用开机自启动设置: {Value}", AppSettings.Instance.LaunchAtStartup.Value);
        platformService.SetLaunchAtStartup(AppSettings.Instance.LaunchAtStartup.Value);
    }

    private void SubscribeToLaunchAtStartupChanges(IPlatformService platformService)
    {
        AppSettings.Instance.LaunchAtStartup.ValueChanged += (newValue) =>
        {
            _logger.Information("开机自启动设置变更，新值: {Value}", newValue);
            platformService.SetLaunchAtStartup(newValue);
        };
    }

    private void ApplyUrlSchemaRegisteredSetting(IPlatformService platformService)
    {
        _logger.Information("应用 URL 协议注册设置: {Value}", AppSettings.Instance.UrlSchemaRegistered.Value);
        platformService.IsUrlSchemaRegistered = AppSettings.Instance.UrlSchemaRegistered.Value;
    }

    private void SubscribeToUrlSchemaRegisteredChanges(IPlatformService platformService)
    {
        AppSettings.Instance.UrlSchemaRegistered.ValueChanged += (newValue) =>
        {
            _logger.Information("URL 协议注册设置变更，新值: {Value}", newValue);
            platformService.IsUrlSchemaRegistered = newValue;
        };
    }

    private void SetupUrlSchemeHandling()
    {
        var urlIpcService = Services.GetRequiredService<IUrlIpcService>();
        var urlSchemeService = Services.GetRequiredService<IUrlSchemeService>();

        RegisterUrlRoutes(urlSchemeService);

        urlIpcService.StartServer(url => Dispatcher.UIThread.Post(() => urlSchemeService.Handle(url)));

        InstallMacOSUrlSchemeHandler(urlSchemeService);

        // 命令行带来的 URL 由 Program 暂存（此时容器尚未建立），此处转交给容器中的服务统一处理
        foreach (var url in Program.TakePendingStartupUrls())
        {
            urlSchemeService.EnqueueStartupUrl(url);
        }

        urlSchemeService.FlushStartupUrls();
    }

    private void RegisterUrlRoutes(IUrlSchemeService urlSchemeService)
    {
        urlSchemeService.RegisterRoute(string.Empty, _ => ShowMainWindow());
        urlSchemeService.RegisterRoute("open", _ => ShowMainWindow());
        urlSchemeService.RegisterRoute("app", _ => ShowMainWindow());
        urlSchemeService.RegisterRoute("settings", _ => OpenSettingsWindow());
    }

    private void InstallMacOSUrlSchemeHandler(IUrlSchemeService urlSchemeService)
    {
        if (!OperatingSystem.IsMacOS()) return;

        Services.GetRequiredService<IMacOSUrlSchemeService>()
            .Install(url => Dispatcher.UIThread.Post(() => urlSchemeService.Handle(url)));
    }

    private void ApplyThemeMode()
    {
        var themeMode = AppSettings.Instance.ThemeMode.Value;
        _logger.Information("应用外观样式设置: {Value}", themeMode);
        RequestedThemeVariant = themeMode switch
        {
            ThemeMode.Light => ThemeVariant.Light,
            ThemeMode.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }

    private void SubscribeToThemeModeChanges()
    {
        AppSettings.Instance.ThemeMode.ValueChanged += (newValue) =>
        {
            _logger.Information("外观样式设置变更，新值: {Value}", newValue);
            Dispatcher.UIThread.Post(ApplyThemeMode);
        };
    }

    private void ApplyThemeAccentColor()
    {
        ThemeAccentHelper.Apply(AppSettings.Instance.ThemeAccentColor.Value);
    }

    private void SubscribeToThemeAccentColorChanges()
    {
        AppSettings.Instance.ThemeAccentColor.ValueChanged += (newValue) =>
        {
            _logger.Information("主题色设置变更，新值: {Value}", newValue);
            Dispatcher.UIThread.Post(ApplyThemeAccentColor);
        };
    }

    private void SetupTrayIcon()
    {
        var trayIcons = TrayIcon.GetIcons(this);
        if (trayIcons.Count > 0)
        {
            _trayIcon = trayIcons[0];
            _trayIcon.ToolTipText = "方圆作业板";
            
            if (_trayIcon.Menu != null && _trayIcon.Menu.Items.Count > 0)
            {
                foreach (var item in _trayIcon.Menu.Items)
                {
                    if (item is NativeMenuItem menuItem)
                    {
                        menuItem.Click += TrayMenuItem_Click;
                    }
                }
            }
        }
    }

    private void TrayMenuItem_Click(object? sender, EventArgs e)
    {
        if (sender is not NativeMenuItem menuItem)
            return;

        var header = menuItem.Header?.ToString();

        // 托盘菜单点击可能在非 UI 线程（如 Linux 的 DBus）回调，
        // 统一投递到 UI 线程，确保异常能被 Dispatcher.UnhandledException 捕获。
        Dispatcher.UIThread.Post(() => HandleTrayMenuItemClick(header));
    }

    private void HandleTrayMenuItemClick(string? header)
    {
        switch (header)
        {
            case "显示主窗口":
                ShowMainWindow();
                break;
            case "显示/隐藏浮窗":
                ToggleFloatingButton();
                break;
            case "打开设置窗口":
                OpenSettingsWindow();
                break;
            case "重启":
                RestartApplication();
                break;
            case "退出":
                ExitApplication();
                break;
        }
    }

    private void OpenSettingsWindow()
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = Services.GetRequiredService<SettingsWindow>();
            _settingsWindow.Closed += (s, e) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        else
        {
            _settingsWindow.Activate();
            _settingsWindow.Show();
        }
    }

    public void OpenHomeworkAssignmentRemindWindow()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OpenHomeworkAssignmentRemindWindow);
            return;
        }

        try
        {
            var remindWindow = Services.GetRequiredService<HomeworkAssignmentRemindWindow>();
            remindWindow.Show();
            remindWindow.Activate();
        }
        catch (Exception e)
        {
            _logger.Error(e, "打开作业提醒窗口失败");
        }
    }

    private void ToggleFloatingButton()
    {
        if (_floatingButtonWindow != null)
        {
            if (_floatingButtonWindow.IsVisible)
            {
                HideFloatingButton();
            }
            else
            {
                ShowFloatingButton();
            }
        }
    }

    public void RestartApplication()
    {
        if (_desktopLifetime == null)
            return;

        // 优先重启 Launcher：待应用的更新由 Launcher 应用，直接重启自身会跳过这一步。
        var entryPoint = LauncherContext.ResolveRestartEntryPoint();
        if (string.IsNullOrEmpty(entryPoint))
        {
            _logger.Warning("无法确定重启入口，取消重启");
            return;
        }

        // 工作目录决定 Data/、Outputs/、Logs/ 与 Temp/ 的位置，必须与 Launcher 保持一致，
        // 否则重启后读写到的是另一份数据。
        var workingDirectory = LauncherContext.RootDirectory;

        _logger.Information("重启应用程序: {EntryPoint}", entryPoint);
        Program.ReleaseLock();
        _desktopLifetime.Shutdown();

        try
        {
            var startInfo = new ProcessStartInfo(entryPoint)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = true,
            };
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "重启应用程序失败: {EntryPoint}", entryPoint);
        }
    }

    public void ExitApplication()
    {
        _desktopLifetime?.Shutdown();
    }

    /// <summary>
    /// 创建主界面与浮窗。两者只在首次启动完成后建立；运行时若窗口被系统销毁，
    /// 再次打开前由 <see cref="ShowMainWindow"/> 重新创建。
    /// </summary>
    private void CreateMainWindows()
    {
        if (_desktopLifetime is null)
            return;

        if (_mainWindow is null)
        {
            _mainWindow = Services.GetRequiredService<MainWindow>();
            _mainWindow.WindowMinimized += MainWindow_WindowMinimized;
            _mainWindow.WindowDeactivated += MainWindow_WindowDeactivated;
            _mainWindow.Closing += MainWindow_Closing;
            _mainWindow.Closed += MainWindow_Closed;

            // 桌面驻留窗口需要留在所有普通窗口的底层，并像桌面组件一样
            // 从任务栏和 Alt+Tab 切换列表中隐藏；全屏模式保持原来的行为。
            if (IsDesktopResident)
            {
                var platformService = Services.GetRequiredService<IPlatformService>();
                platformService.SetBottommost(_mainWindow);
                platformService.HideFromTaskbar(_mainWindow);
                platformService.HideFromAltTab(_mainWindow);
            }
        }

        if (_floatingButtonWindow is null)
        {
            var platformService = Services.GetRequiredService<IPlatformService>();
            _floatingButtonWindow = new FloatingButtonWindow();
            if (IsDesktopResident)
                platformService.SetBottommost(_floatingButtonWindow);
            else
                platformService.SetTopmost(_floatingButtonWindow);
            platformService.DisableFocus(_floatingButtonWindow);
            platformService.HideFromTaskbar(_floatingButtonWindow);
            platformService.HideFromAltTab(_floatingButtonWindow);
            _floatingButtonWindow.FloatingButtonClicked += FloatingButtonWindow_FloatingButtonClicked;
            _floatingButtonWindow.Closing += FloatingButtonWindow_Closing;
            _floatingButtonWindow.Closed += FloatingButtonWindow_Closed;
        }

        if (IsDesktopResident)
        {
            // 桌面驻留模式启动时只显示主界面，浮窗仅在主界面最小化后显示。
            _desktopLifetime.MainWindow = _mainWindow;
            return;
        }

        // 浮窗是真实的主窗口：常驻、不随主界面关闭，用户也关不掉。
        _desktopLifetime.MainWindow = _floatingButtonWindow;
        _floatingButtonWindow.ShowWithAnimation();
    }

    private async void MainWindow_WindowMinimized(object? sender, EventArgs e)
    {
        // 最小化时显示浮窗（桌面驻留模式下浮窗置底），稍后隐藏主界面。
        // 记录代次：如果这 200ms 内用户点击浮窗/从托盘恢复主界面，恢复操作会递增代次，
        // 这里的延迟隐藏自行取消，避免刚恢复的主界面又被藏起来。
        var generation = ++_minimizeHideGeneration;
        ShowFloatingButton();
        await Task.Delay(200);
        if (generation != _minimizeHideGeneration)
            return;
        if (_mainWindow is { WindowState: WindowState.Minimized })
            _mainWindow.Hide();
    }

    private void MainWindow_WindowDeactivated(object? sender, EventArgs e)
    {
        if (_mainWindow != null && _mainWindow.WindowState == Avalonia.Controls.WindowState.Minimized)
        {
            ShowFloatingButton();
        }
    }

    /// <summary>
    /// 主界面被用户关闭（任务栏关闭、Alt+F4）时，只隐藏而不销毁窗口，
    /// 下次打开仍可正常 Show；真正退出由托盘菜单「退出」/ 异常窗口「退出」走 <see cref="ExitApplication"/>。
    /// 应用退出（Shutdown / 系统关机）时不能取消，否则进程会在窗口关闭请求上卡住。
    /// </summary>
    private void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (IsExiting(e.CloseReason))
            return;

        e.Cancel = true;
        _mainWindow?.Hide();
    }

    private void FloatingButtonWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        // 应用正在退出：放行，不能取消，否则 Shutdown 会一直卡在关窗上
        if (IsExiting(e.CloseReason))
            return;

        // 浮窗是真实主窗口，用户从任务栏关掉它也等同于退出。
        // 直接 Close 会再次走进本方法，真正退出交给 Shutdown 的 ApplicationShutdown 分支。
        e.Cancel = true;
        ExitApplication();
    }

    /// <summary>
    /// 本次关闭是否由应用退出（Shutdown）或系统关机发起。这类关闭必须放行，
    /// 否则 <see cref="ClassicDesktopStyleApplicationLifetime.Shutdown"/> 会卡在窗口上。
    /// </summary>
    private static bool IsExiting(WindowCloseReason reason) =>
        reason is WindowCloseReason.ApplicationShutdown
            or WindowCloseReason.OSShutdown
            or WindowCloseReason.OwnerWindowClosing;

    private void FloatingButtonWindow_Closed(object? sender, EventArgs e)
    {
        // 窗口已经销毁（例如系统强制关闭），标记为空，下次使用时重建
        _floatingButtonWindow = null;
    }

    private void FloatingButtonWindow_FloatingButtonClicked(object? sender, EventArgs e)
    {
        // 浮窗现在是常驻侧边栏，打开主界面后保持显示
        ShowMainWindow();
    }

    public void HideMainWindow()
    {
        if (_mainWindow is null) return;
        ShowFloatingButton();
        _mainWindow.Hide();
    }

    /// <summary>
    /// 打开主界面。窗口若已被关闭销毁（用户从任务栏关掉、系统回收等），先重建再显示，
    /// 避免对已关闭窗口调用 Show 抛出“Cannot re-show a closed window.”。
    /// </summary>
    public void ShowMainWindow()
    {
        if (_desktopLifetime is null) return;

        if (_mainWindow is null)
            CreateMainWindows();
        if (_mainWindow is null) return;

        if (IsDesktopResident)
        {
            // 取消稍后仍会执行的“最小化后隐藏主界面”，否则刚显示的主界面会被再次隐藏。
            _minimizeHideGeneration++;

            // 桌面驻留窗口保持普通窗口状态，位置与尺寸由 MainWindow 自己从设置恢复。
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;

            // 重新显示主界面时收起浮窗。
            if (_floatingButtonWindow is { IsVisible: true })
                HideFloatingButton();
        }
        else
        {
            _mainWindow.WindowState = WindowState.FullScreen;
        }

        _mainWindow.Activate();
        _mainWindow.Show();
        // 每次打开主界面都重新加载并播放卡片入场动画。
        _mainWindow.HomeworkPanel.Refresh(animateCards: true);
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _mainWindow))
            return;

        // 窗口已经销毁，之后的打开请求必须重新创建
        _mainWindow = null;
    }

    private void ShowFloatingButton()
    {
        _floatingButtonWindow?.ShowWithAnimation();
    }

    private void HideFloatingButton()
    {
        _floatingButtonWindow?.HideWithAnimation();
    }

    private async Task StartupUpdateCheckAsync(IUpdateService updateService, IPlatformService platformService)
    {
        var behavior = AppSettings.Instance.UpdateCheckBehavior.Value;
        if (behavior == UpdateCheckBehavior.Nothing)
        {
            _logger.Information("更新行为为“不执行任何操作”，跳过启动时检查更新");
            return;
        }

        CheckUpdateResponse? update;
        try
        {
            update = await updateService.CheckUpdateAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "启动时检查更新失败");
            return;
        }

        if (update is null || !update.HasUpdate)
        {
            _logger.Information("启动时检查更新完成，当前已是最新版本");
            return;
        }

        _logger.Information("启动时检查更新发现新版本: {Version}，更新行为: {Behavior}，是否强制更新: {IsForceUpdate}",
            update.LatestVersion, behavior, update.IsForceUpdate);

        if (update.IsForceUpdate)
        {
            _logger.Information("检测到强制更新，忽略更新行为直接下载并安装");
            await DownloadUpdateAsync(updateService, update, installImmediately: true);
            return;
        }

        switch (behavior)
        {
            case UpdateCheckBehavior.NoticeImmediately:
                SendUpdateNotification(platformService, update);
                break;
            case UpdateCheckBehavior.DownloadImmediately:
                await DownloadUpdateAsync(updateService, update, installImmediately: false);
                break;
            case UpdateCheckBehavior.InstallImmediately:
                await DownloadUpdateAsync(updateService, update, installImmediately: true);
                break;
        }
    }

    private void SendUpdateNotification(IPlatformService platformService, CheckUpdateResponse update)
    {
        var title = "方圆作业板 更新";
        var body = $"发现新版本 {update.LatestVersion}。";
        if (!string.IsNullOrWhiteSpace(update.UpdateLog))
            body += $"\n{update.UpdateLog}";

        _logger.Information("发送系统更新通知: {Title}", title);
        platformService.SendNotification(title, body);
    }

    private async Task DownloadUpdateAsync(IUpdateService updateService, CheckUpdateResponse update, bool installImmediately)
    {
        var window = _desktopLifetime?.MainWindow;
        if (window is null)
        {
            try
            {
                await updateService.DownloadUpdateAsync(update);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "启动时下载更新失败");
            }
            return;
        }

        using var cts = new CancellationTokenSource();

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Width = 300
        };
        var statusText = new TextBlock { Text = "下载进度 0%" };
        var contentPanel = new StackPanel
        {
            Spacing = 12,
            Children = { statusText, progressBar }
        };

        var dialog = new FAContentDialog
        {
            Title = $"正在下载更新 {update.LatestVersion}",
            Content = contentPanel,
            CloseButtonText = "取消"
        };
        dialog.CloseButtonClick += (_, _) =>
        {
            cts.Cancel();
            dialog.Hide();
        };

        var progress = new Progress<double>(value =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                progressBar.Value = value;
                statusText.Text = $"下载进度 {value:F0}%";
            });
        });

        var showTask = dialog.ShowAsync(window);

        string? filePath = null;
        var cancelled = false;
        var downloadFailed = false;
        try
        {
            filePath = await updateService.DownloadUpdateAsync(update, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            _logger.Information("用户取消了更新下载");
        }
        catch (Exception ex)
        {
            downloadFailed = true;
            _logger.Error(ex, "启动时下载更新失败");
        }

        dialog.Hide();
        await showTask;

        if (cancelled)
            return;

        if (downloadFailed || filePath is null)
        {
            await ShowUpdateFailedDialogAsync(window);
            return;
        }

        if (installImmediately)
            await ShowRestartDialogAsync(window);
        else
            await ShowDownloadCompletedDialogAsync(window);
    }

    private async Task ShowDownloadCompletedDialogAsync(Window window)
    {
        var dialog = new FAContentDialog
        {
            Title = "更新下载完成",
            Content = "更新已下载完成，将在下次启动时应用。",
            CloseButtonText = "知道了"
        };
        dialog.CloseButtonClick += (_, _) => dialog.Hide();
        await dialog.ShowAsync(window);
    }

    private async Task ShowRestartDialogAsync(Window window)
    {
        var dialog = new FAContentDialog
        {
            Title = "更新已就绪",
            Content = "更新已下载完成，需要重启软件以应用更新。",
            PrimaryButtonText = "立即重启",
            CloseButtonText = "稍后"
        };
        dialog.PrimaryButtonClick += (_, _) =>
        {
            dialog.Hide();
            RestartApplication();
        };
        dialog.CloseButtonClick += (_, _) => dialog.Hide();
        await dialog.ShowAsync(window);
    }

    private async Task ShowUpdateFailedDialogAsync(Window window)
    {
        var dialog = new FAContentDialog
        {
            Title = "更新下载失败",
            Content = "更新下载失败，请稍后重试。",
            CloseButtonText = "知道了"
        };
        dialog.CloseButtonClick += (_, _) => dialog.Hide();
        await dialog.ShowAsync(window);
    }
}
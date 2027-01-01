using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ImmersingHomework.Enums;
using Serilog;

namespace ImmersingHomework.Helper;

/// <summary>
/// 反弹窗拦截：让本软件的窗口不那么容易被“按标题 / 按截屏内容 / 按窗口行为”识别的
/// 弹窗拦截工具盯上，并在窗口被外部关闭、隐藏、压低层级或移出屏幕时尽量自愈。
/// </summary>
/// <remarks>
/// <para>
/// 对应 <c>ClassIslandHide</c> 分析文档中的三层处理：
/// </para>
/// <list type="number">
/// <item>基础档：在窗口显示前把托管标题和原生标题都替换成 8~31 位随机字符串，并吞掉之后的
/// <c>WM_SETTEXT</c>，防止程序自己再把真实标题写回原生窗口；</item>
/// <item>进阶档：在基础档之上调用 <c>SetWindowDisplayAffinity</c>，让窗口内容在常见截屏 / 录屏中不可见；
/// 外部关闭窗口时立刻重开，并拦截隐藏 / 最小化 / 移出屏幕等强制关窗动作；</item>
/// <item>强力档：进程名伪装由 <see cref="AntiPopupProcessCamouflage"/> 在进程启动前完成，
/// 本类再把窗口伪装成工具窗口，降低被拦截器当作普通应用窗口处理的概率。</item>
/// </list>
/// <para>
/// 只在 Windows 上生效。WDA 不是 DRM，无法阻止拍照、内核采集或 UI Automation；
/// 用户态也无法阻止 <c>TerminateProcess</c> 这类硬结束进程的行为。
/// </para>
/// </remarks>
public static class AntiPopupProtection
{
    private const uint WDA_MONITOR = 0x0000_0001;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x0000_0011;

    private const uint WM_SETTEXT = 0x000C;
    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_GETTEXTLENGTH = 0x000E;

    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;
    private const uint WM_SHOWWINDOW = 0x0018;
    private const uint WM_WINDOWPOSCHANGING = 0x0046;
    private const uint WM_SYSCOMMAND = 0x0112;

    private const uint SC_MINIMIZE = 0xF020;
    private const uint SIZE_MINIMIZED = 1;

    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TOPMOST = 0x0000_0008;
    private const uint WS_EX_TOOLWINDOW = 0x0000_0080;
    private const uint WS_EX_APPWINDOW = 0x0004_0000;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_HIDEWINDOW = 0x0080;

    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_RESTORE = 9;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private static readonly nint HWND_TOP = 0;
    private static readonly nint HWND_BOTTOM = 1;
    private static readonly nint HWND_TOPMOST = -1;

    /// <summary>
    /// 用户主动隐藏主界面 / 浮窗时，给原生 <c>WM_SHOWWINDOW</c> 留出的放行窗口。
    /// <c>Window.Hide()</c> 会先调用平台隐藏、后设置 <c>IsVisible=false</c>，因此不能靠托管状态判断。
    /// </summary>
    private const long AllowHideMilliseconds = 1000;

    /// <summary>
    /// 窗口刚显示时先不要自愈，避免和 Avalonia 自己的 Show / 动画抢状态。
    /// </summary>
    private const long SuppressHealMilliseconds = 250;

    /// <summary>
    /// 外部在这么短时间内反复关闭同一窗口时，说明拦截器在持续针对已经重开过的窗口。
    /// 继续“关闭再重建”会让窗口不断消失又重新出现，因此后续关闭请求直接取消，避免闪烁。
    /// </summary>
    private const long CloseFlapWindowMilliseconds = 3000;

    /// <summary>
    /// 窗口标题字符集与 ClassIslandHide 保持一致：字母、数字和常见符号，长度 8~31。
    /// </summary>
    private static readonly string TitleCharset = AntiPopupRandomString.TitleCharset;

    private static readonly ConditionalWeakTable<Window, HardeningState> States = new();
    private static readonly ILogger Logger = Log.ForContext(typeof(AntiPopupProtection));

    private static AntiPopupLevel _level;
    private static bool _installed;
    private static volatile bool _allowClose;
    private static DispatcherTimer? _windowWatcher;

    /// <summary>
    /// 按窗口类型记录上一次外部关闭的时间。外部关闭后窗口会被销毁并重建，
    /// 新实例的 <see cref="HardeningState"/> 是全新的，所以跨实例的连续关闭检测必须放在静态表里。
    /// </summary>
    private static readonly Dictionary<Type, long> LastExternalCloseTicks = new();

    /// <summary>
    /// 在创建任何窗口之前调用一次。档位只在启动时读取，运行中切换不会生效。
    /// </summary>
    public static void Initialize(AntiPopupLevel level)
    {
        _level = level;

        if (!OperatingSystem.IsWindows())
        {
            Logger.Debug("反弹窗拦截：非 Windows 平台，跳过");
            return;
        }

        if (level == AntiPopupLevel.Off)
        {
            Logger.Information("反弹窗拦截：已关闭");
            return;
        }

        if (_installed)
            return;

        _installed = true;

        // 所有 Window（含对话框、设置窗口、插件窗口）在 Show / ShowDialog 之前都会触发该事件。
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => HardenWindow(window));

        if (level >= AntiPopupLevel.Enhanced)
            StartWindowWatcher();

        Logger.Information("反弹窗拦截已启用: {Level}", level);

        // Install 之前可能已经创建过窗口（例如异常兜底窗口），补一遍。
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var window in desktop.Windows)
                HardenWindow(window);
        }
    }

    /// <summary>
    /// 在窗口显示前提前安装强制关窗保护。进阶 / 强力档下 <see cref="HardenWindow"/> 会自动
    /// 保护所有窗口，这里保留给主界面 / 浮窗，让钩子在它们创建后、显示前就就位。
    /// </summary>
    public static void ProtectWindow(Window window)
    {
        if (!OperatingSystem.IsWindows() || _level < AntiPopupLevel.Enhanced)
            return;

        var state = States.GetOrCreateValue(window);
        state.SuppressHealUntil = Environment.TickCount64 + SuppressHealMilliseconds;

        EnsureProtection(window, state);

        if (_level >= AntiPopupLevel.Maximum)
            ApplyToolWindowDisguise(window, state);
    }

    /// <summary>
    /// 在程序自己准备隐藏窗口前调用。<c>Window.Hide()</c> 先隐藏原生窗口、后更新
    /// <see cref="Visual.IsVisibleProperty"/>，因此需要显式放行一次外部隐藏拦截。
    /// </summary>
    public static void AllowNextHide(Window window)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var state = States.GetOrCreateValue(window);
        state.AllowHideUntil = Environment.TickCount64 + AllowHideMilliseconds;
    }

    /// <summary>
    /// 在程序自己准备把窗口放到底层（桌面驻留模式）前调用。
    /// 反弹窗拦截会阻止外部的 <c>HWND_BOTTOM</c> 请求，这里只放行紧接着的一次应用主动置底。
    /// </summary>
    public static void AllowNextBottommost(Window window)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var state = States.GetOrCreateValue(window);
        state.AllowNextBottommost = true;
    }

    /// <summary>
    /// 应用真正退出 / 重启 / 系统关机时调用，放行被保护窗口的关闭请求。
    /// </summary>
    public static void AllowCloseForShutdown()
    {
        _allowClose = true;
    }

    /// <summary>
    /// 注册窗口被外部关闭后用于立刻重建 / 重开的动作。只在进阶 / 强力档下生效。
    /// 程序自己的关闭（按钮、退出、重启、系统关机）不会触发该回调。
    /// </summary>
    public static void RegisterReopenHandler(Window window, Action reopen)
    {
        if (!OperatingSystem.IsWindows() || _level < AntiPopupLevel.Enhanced)
            return;

        var state = States.GetOrCreateValue(window);
        state.ReopenHandler = reopen;
    }

    /// <summary>
    /// 当前窗口是否正处于“外部关闭后等待立刻重开”的过程中。窗口的 Closed 处理器可用它
    /// 区分“真正退出 / 程序主动关闭”和“被外部关闭后马上重建”。
    /// </summary>
    public static bool IsReopenPending(Window window) =>
        OperatingSystem.IsWindows() &&
        States.TryGetValue(window, out var state) &&
        state.ReopenPending;

    private static void HardenWindow(Window window)
    {
        if (_level == AntiPopupLevel.Off || !OperatingSystem.IsWindows())
            return;

        var state = States.GetOrCreateValue(window);
        if (state.Hardened)
        {
            // 已经装过钩子：重新显示时也换一个新的随机标题。
            if (_level >= AntiPopupLevel.Enhanced)
                EnsureProtection(window, state);

            RefreshJunkTitle(window, state);
            state.SuppressHealUntil = Environment.TickCount64 + SuppressHealMilliseconds;
            return;
        }

        state.Hardened = true;
        state.JunkTitle = NewJunkTitle();
        state.SuppressHealUntil = Environment.TickCount64 + SuppressHealMilliseconds;

        // 进阶 / 强力档保护所有窗口（主界面、浮窗、设置、欢迎向导、异常窗口、提醒窗口等），
        // 不只是会直接导致进程退出的主界面和浮窗。钩子放在标题钩子之前，保证标题钩子的返回值
        // 是组合回调的最终返回值。
        if (_level >= AntiPopupLevel.Enhanced)
            EnsureProtection(window, state);

        ApplyTitleShield(window, state);

        if (_level >= AntiPopupLevel.Enhanced)
            ApplyDisplayAffinity(window);

        // 强力档把普通窗口也伪装成工具窗口，避免在任务栏 / Alt+Tab 中暴露成独立应用。
        if (_level >= AntiPopupLevel.Maximum)
            ApplyToolWindowDisguise(window, state);
    }

    private static void EnsureProtection(Window window, HardeningState state)
    {
        if (!OperatingSystem.IsWindows() || _level < AntiPopupLevel.Enhanced)
            return;

        state.CloseProtected = true;
        InstallProtectionHook(window, state);
        InstallCloseWatcher(window, state);

        if (state.ProtectionLogged)
            return;

        state.ProtectionLogged = true;
        Logger.Information("反弹窗拦截：已为 {Window} 启用强制关窗保护", window.GetType().Name);
    }

    /// <summary>
    /// 外部关闭不再硬拦死：让关闭真正发生，并在 Closed 的同一轮消息里立刻重建 / 重开，
    /// 避免拦截器因为“窗口关不掉”而升级到结束进程。程序主动关闭、退出、重启和系统关机
    /// 都不走这里的重开逻辑。
    /// </summary>
    private static void InstallCloseWatcher(Window window, HardeningState state)
    {
        if (state.CloseWatcherInstalled)
            return;

        state.CloseWatcherInstalled = true;

        window.Closing += (_, e) => OnProtectedWindowClosing(window, state, e);
        window.Closed += (_, _) => OnProtectedWindowClosed(window, state);
    }

    private static void OnProtectedWindowClosing(Window window, HardeningState state, WindowClosingEventArgs e)
    {
        if (_level < AntiPopupLevel.Enhanced || !state.CloseProtected || _allowClose)
        {
            state.ReopenPending = false;
            return;
        }

        // 程序内 Close()（设置关闭按钮、提醒窗口按钮、重启前关窗等）以及应用退出 / 系统关机：
        // 照常关闭，不重开。
        if (e.IsProgrammatic || e.CloseReason != WindowCloseReason.WindowClosing)
        {
            state.ReopenPending = false;
            return;
        }

        // 用户已经用最小化按钮隐藏的窗口（主界面 / 浮窗）被外部关闭时，不把它强行弹出来，
        // 等下次 ShowMainWindow / 托盘显示浮窗时再按需重建。
        if (!window.IsVisible)
        {
            state.ReopenPending = false;
            return;
        }

        var windowType = window.GetType();
        var now = Environment.TickCount64;
        var repeatedClose = LastExternalCloseTicks.TryGetValue(windowType, out var lastCloseTick) &&
                            now - lastCloseTick <= CloseFlapWindowMilliseconds;
        LastExternalCloseTicks[windowType] = now;

        // 强力档下拦截器可能盯着重开后的新窗口反复关闭：每次真的销毁再重建会产生明显闪烁。
        // 第一次关闭仍按原策略真正关闭并立刻重开，避免拦截器误以为窗口“关不掉”而升级；
        // 但如果紧接着又被关闭，说明拦截器根本没有停止，此时直接取消关闭并换掉窗口标题，
        // 让窗口保持显示。连续取消不会产生任何可见的隐藏 / 重建过程，也就不会闪烁。
        if (_level >= AntiPopupLevel.Maximum && repeatedClose)
        {
            e.Cancel = true;
            state.ReopenPending = false;
            RefreshJunkTitle(window, state);
            LogBlocked(state, "关闭");
            return;
        }

        state.ReopenPending = true;
    }

    private static void OnProtectedWindowClosed(Window window, HardeningState state)
    {
        state.WindowClosed = true;

        if (!state.ReopenPending)
            return;

        if (_allowClose)
        {
            state.ReopenPending = false;
            return;
        }

        var reopen = state.ReopenHandler;
        if (reopen is null)
        {
            state.ReopenPending = false;
            Logger.Warning("反弹窗拦截：{Window} 被关闭，但没有注册重开动作", window.GetType().Name);
            return;
        }

        Logger.Information("反弹窗拦截：{Window} 被关闭，立即重开", window.GetType().Name);

        // 等这次关闭 / 销毁消息结束后，在下一轮 UI 消息最先执行重建，窗口不会在屏幕上留下空档。
        Dispatcher.UIThread.Post(() =>
        {
            state.ReopenPending = false;

            if (_allowClose)
                return;

            try
            {
                reopen();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "反弹窗拦截：立即重开 {Window} 失败", window.GetType().Name);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 窗口每次重新显示时都换一个随机标题。ClassIslandHide 在
    /// <c>EnsureStateBeforeShow</c> 里做同样的事，只是这里用 Avalonia 的可见性变化来触发。
    /// 同时监听 <see cref="Window.TitleProperty"/>，防止程序把托管标题改回真实值后
    /// 被 UI Automation 等读取到。
    /// </summary>
    private static void OnWindowPropertyChanged(Window window, HardeningState state,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.TitleProperty)
        {
            if (window.Title == state.JunkTitle)
                return;

            state.JunkTitle = NewJunkTitle();
            window.Title = state.JunkTitle;

            if (state.NativeTitleShieldInstalled)
                SetNativeTitle(window, state);

            return;
        }

        if (e.Property != Visual.IsVisibleProperty)
            return;

        state.SuppressHealUntil = Environment.TickCount64 + SuppressHealMilliseconds;
        if (!window.IsVisible)
            return;

        // 窗口重新显示后，之前为“程序主动隐藏”留下的放行窗口立即失效。
        state.AllowHideUntil = 0;
        RefreshJunkTitle(window, state);
    }

    private static void RefreshJunkTitle(Window window, HardeningState state)
    {
        state.JunkTitle = NewJunkTitle();
        window.Title = state.JunkTitle;

        if (state.NativeTitleShieldInstalled)
            SetNativeTitle(window, state);
    }

    /// <summary>
    /// 把托管标题和原生标题都改成随机字符串，并拦截后续的原生标题写入。
    /// 托管标题一并替换是为了避免 UI Automation 从 <see cref="Window.Title"/> 读到真实值。
    /// </summary>
    private static void ApplyTitleShield(Window window, HardeningState state)
    {
        var hwnd = GetHandle(window);
        if (hwnd == 0)
        {
            // 正常情况下 WindowOpenedEvent 触发时 HWND 已经存在。这里只是兜底：
            // 拿不到原生句柄时退化为修改 Avalonia 的 Title，并持续纠正。
            Logger.Debug("反弹窗拦截：窗口尚无原生句柄，退化为托管标题伪装");
            ApplyManagedTitleFallback(window, state);
            return;
        }

        try
        {
            // 托管标题和原生标题都写成随机串：前者挡住 UI Automation，后者挡住窗口枚举。
            // 然后安装 WndProc 钩子吞掉后续 WM_SETTEXT。
            window.Title = state.JunkTitle;
            SetNativeTitle(window, state);

            Win32Properties.AddWndProcHookCallback(window, (nint _, uint msg, nint wParam, nint lParam, ref bool handled) =>
            {
                // 与 WindowsTitleBarDrag 的 WndProc 钩子叠加时，multicast 只取最后一个回调的返回值；
                // 本钩子通常排在拖动钩子之后，必须把标题栏 HTCAPTION 原样返回，否则窗口无法拖动。
                if (msg == WM_NCHITTEST &&
                    WindowsTitleBarDrag.TryGetHitTestResult(window, lParam, out var dragResult))
                {
                    handled = true;
                    return dragResult;
                }

                switch (msg)
                {
                    case WM_SETTEXT:
                        // 我们自己换标题时放行一次，其余来自 Avalonia / 程序代码的标题写入全部吞掉。
                        if (state.AllowNextSetText)
                        {
                            state.AllowNextSetText = false;
                            return 0;
                        }

                        handled = true;
                        return 0;

                    case WM_GETTEXTLENGTH:
                        handled = true;
                        return (nint)state.JunkTitle.Length;

                    case WM_GETTEXT:
                        handled = true;
                        var capacity = (int)wParam;
                        if (capacity <= 1 || lParam == 0)
                            return 0;

                        var count = Math.Min(state.JunkTitle.Length, capacity - 1);
                        var chars = state.JunkTitle.ToCharArray(0, count);
                        Marshal.Copy(chars, 0, lParam, count);
                        Marshal.WriteInt16(lParam, count * 2, 0);
                        return (nint)count;
                }

                return 0;
            });

            state.NativeTitleShieldInstalled = true;

            // 首次显示、隐藏后再次显示都会触发 IsVisible 变化，借此重新生成随机标题。
            window.PropertyChanged += (_, e) => OnWindowPropertyChanged(window, state, e);

            Logger.Debug("反弹窗拦截：已替换窗口原生标题 {Title}", state.JunkTitle);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "反弹窗拦截：设置窗口标题伪装失败");
            ApplyManagedTitleFallback(window, state);
        }
    }

    /// <summary>
    /// 直接写入原生标题。WndProc 钩子会吞掉 WM_SETTEXT，因此这里临时放行一次。
    /// </summary>
    private static void SetNativeTitle(Window window, HardeningState state)
    {
        var hwnd = GetHandle(window);
        if (hwnd == 0)
        {
            window.Title = state.JunkTitle;
            return;
        }

        state.AllowNextSetText = true;
        try
        {
            SetWindowText(hwnd, state.JunkTitle);
        }
        finally
        {
            state.AllowNextSetText = false;
        }
    }

    private static void ApplyManagedTitleFallback(Window window, HardeningState state)
    {
        if (state.ManagedTitleFallbackInstalled)
            return;

        state.ManagedTitleFallbackInstalled = true;
        window.Title = state.JunkTitle;

        window.PropertyChanged += (_, e) =>
        {
            if (e.Property != Window.TitleProperty)
                return;
            if (window.Title == state.JunkTitle)
                return;

            state.JunkTitle = NewJunkTitle();
            window.Title = state.JunkTitle;
        };
    }

    /// <summary>
    /// 安装“外部关闭后立刻重开”监听，以及隐藏 / 最小化 / 移出屏幕拦截钩子。
    /// 与标题钩子分开安装，这样标题伪装失败时仍然可以保护窗口。
    /// </summary>
    private static void InstallProtectionHook(Window window, HardeningState state)
    {
        if (state.ProtectionHookInstalled)
            return;

        try
        {
            Win32Properties.AddWndProcHookCallback(window, (nint hwnd, uint msg, nint wParam, nint lParam,
                ref bool handled) => ProtectionWndProc(window, state, hwnd, msg, wParam, lParam, ref handled));

            state.ProtectionHookInstalled = true;
            Logger.Debug("反弹窗拦截：已安装强制关窗保护钩子");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "反弹窗拦截：安装强制关窗保护钩子失败");
        }
    }

    private static nint ProtectionWndProc(Window window, HardeningState state, nint hwnd, uint msg,
        nint wParam, nint lParam, ref bool handled)
    {
        // 本钩子也可能排在标题栏拖动钩子之后；把 HTCAPTION 作为本回调的返回值交给系统。
        if (msg == WM_NCHITTEST &&
            WindowsTitleBarDrag.TryGetHitTestResult(window, lParam, out var dragResult))
        {
            handled = true;
            return dragResult;
        }

        switch (msg)
        {
            // WM_CLOSE 不再拦截：让外部关闭真正完成，再由 Closing / Closed 监听器在下一轮
            // UI 消息里立刻重开窗口。这样拦截器不会因为“窗口关不掉”而升级到结束进程。
            case WM_SYSCOMMAND:
                var command = (uint)(wParam.ToInt64() & 0xFFF0);
                if (state.CloseProtected && command == SC_MINIMIZE && ShouldBlockClose(state))
                {
                    handled = true;
                    LogBlocked(state, "最小化");
                    return 0;
                }

                break;

            case WM_SHOWWINDOW:
                // lParam=0 表示由 ShowWindow 触发的可见性变化；外部隐藏在这时拦住，
                // 程序自己调用 Hide() 前会通过 AllowNextHide 放行。
                if (state.CloseProtected && wParam == 0 && lParam == 0 && ShouldBlockHide(state))
                {
                    handled = true;
                    LogBlocked(state, "隐藏");
                    return 0;
                }

                break;

            case WM_SIZE:
                if (state.CloseProtected && (uint)wParam.ToInt64() == SIZE_MINIMIZED && ShouldBlockClose(state))
                {
                    handled = true;
                    LogBlocked(state, "最小化");
                    return 0;
                }

                break;

            case WM_QUERYENDSESSION:
                // 系统关机 / 注销：这里不设置 handled，让 Avalonia / DefWindowProc 返回
                // “允许结束会话”。多个 WndProc 回调组合时，返回值和 handled 是分开传递的，
                // 贸然设置 handled 可能让最后一个回调的 0 覆盖掉“允许关机”的 1。
                // 此时先不设置放行关闭：如果关机被其他程序取消，保护不应该被永久关掉。
                break;

            case WM_ENDSESSION:
                // wParam != 0 表示会话确实要结束了，此时才放行关闭 / 隐藏 / 自愈。
                if (wParam != 0)
                    _allowClose = true;
                break;

            case WM_WINDOWPOSCHANGING:
                if (state.CloseProtected && lParam != 0)
                    SanitizeWindowPos(window, state, lParam);

                break;
        }

        return 0;
    }

    private static bool ShouldBlockClose(HardeningState state) =>
        state.CloseProtected && !_allowClose;

    private static bool ShouldBlockHide(HardeningState state)
    {
        if (!state.CloseProtected || _allowClose)
            return false;

        return Environment.TickCount64 >= state.AllowHideUntil;
    }

    private static void LogBlocked(HardeningState state, string action)
    {
        state.BlockedCount++;
        if (state.BlockedCount == 1 || state.BlockedCount % 20 == 0)
        {
            Logger.Information("反弹窗拦截：已拦截外部{Action}请求（第 {Count} 次，窗口标题 {Title}）",
                action, state.BlockedCount, state.JunkTitle);
        }
    }

    /// <summary>
    /// 在窗口位置真正改变前修正：阻止被压到最底层、阻止被移到虚拟屏幕之外。
    /// 隐藏动作由 <c>WM_SHOWWINDOW</c> 和自愈轮询兜底。
    /// </summary>
    private static void SanitizeWindowPos(Window window, HardeningState state, nint lParam)
    {
        try
        {
            var pos = Marshal.PtrToStructure<WindowPos>(lParam);
            if (pos.hwnd == 0 || IsIconic(pos.hwnd) ||
                window.WindowState == Avalonia.Controls.WindowState.Minimized)
                return;

            var changed = false;

            if ((pos.flags & SWP_HIDEWINDOW) != 0 &&
                Environment.TickCount64 >= state.AllowHideUntil && !_allowClose)
            {
                // 外部 SetWindowPos(SWP_HIDEWINDOW) 会绕过普通 WM_CLOSE，直接清可见位。
                pos.flags &= ~SWP_HIDEWINDOW;
                changed = true;
                LogBlocked(state, "隐藏");
            }

            if (pos.hwndInsertAfter == HWND_BOTTOM)
            {
                if (state.AllowNextBottommost)
                {
                    // 桌面驻留模式由程序自己发起的置底请求，放行并消费掉这次许可。
                    state.AllowNextBottommost = false;
                }
                else
                {
                    // 拦截器经常用 SetWindowPos(HWND_BOTTOM) 把窗口压到桌面/任务栏后面。
                    // 窗口原本是 Topmost 就恢复 Topmost，否则至少放回普通窗口的最上层。
                    pos.hwndInsertAfter = window.Topmost ? HWND_TOPMOST : HWND_TOP;
                    pos.flags &= ~SWP_NOZORDER;
                    changed = true;
                }
            }

            if (state.HasLastGoodRect && GetWindowRect(pos.hwnd, out var current))
            {
                var x = (pos.flags & SWP_NOMOVE) != 0 ? current.left : pos.x;
                var y = (pos.flags & SWP_NOMOVE) != 0 ? current.top : pos.y;
                var width = (pos.flags & SWP_NOSIZE) != 0
                    ? current.right - current.left
                    : pos.cx;
                var height = (pos.flags & SWP_NOSIZE) != 0
                    ? current.bottom - current.top
                    : pos.cy;

                if (!IntersectsVirtualScreen(x, y, width, height))
                {
                    pos.x = state.LastGoodRect.left;
                    pos.y = state.LastGoodRect.top;
                    pos.cx = state.LastGoodRect.right - state.LastGoodRect.left;
                    pos.cy = state.LastGoodRect.bottom - state.LastGoodRect.top;
                    pos.flags &= ~(SWP_NOMOVE | SWP_NOSIZE);
                    changed = true;
                    LogBlocked(state, "移出屏幕");
                }
            }

            if (changed)
                Marshal.StructureToPtr(pos, lParam, false);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "反弹窗拦截：修正窗口位置失败");
        }
    }

    private static void ApplyDisplayAffinity(Window window)
    {
        var hwnd = GetHandle(window);
        if (hwnd == 0)
        {
            // 极少数情况下窗口句柄在 Opened 之后才就绪，等下一次 Opened 再补。
            window.Opened += RetryOnOpened;
            return;
        }

        ApplyDisplayAffinity(hwnd);

        void RetryOnOpened(object? sender, EventArgs e)
        {
            window.Opened -= RetryOnOpened;
            var retryHwnd = GetHandle(window);
            if (retryHwnd != 0)
                ApplyDisplayAffinity(retryHwnd);
        }
    }

    private static void ApplyDisplayAffinity(nint hwnd)
    {
        if (hwnd == 0)
            return;

        // Win10 2004+ 使用 EXCLUDEFROMCAPTURE，窗口会从截屏中完全消失；
        // 旧系统不支持时退化为 MONITOR，截屏里显示为黑块。
        if (SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
            return;

        var error = Marshal.GetLastWin32Error();
        if (SetWindowDisplayAffinity(hwnd, WDA_MONITOR))
        {
            Logger.Debug("反弹窗拦截：WDA_EXCLUDEFROMCAPTURE 不受支持，已退回 WDA_MONITOR (错误 {Error})", error);
            return;
        }

        Logger.Debug("反弹窗拦截：设置窗口截屏保护失败 (错误 {Error})", Marshal.GetLastWin32Error());
    }

    /// <summary>
    /// 强力档：把窗口伪装成工具窗口。工具窗口不会出现在任务栏 / Alt+Tab，
    /// 一些弹窗拦截器对“工具窗口”不会弹出确认拦截提示。
    /// </summary>
    private static void ApplyToolWindowDisguise(Window window, HardeningState state)
    {
        // 由 Avalonia 维护 ShowInTaskbar，避免只改扩展样式后任务栏按钮仍残留。
        try
        {
            window.ShowInTaskbar = false;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "反弹窗拦截：关闭任务栏图标失败");
        }

        var hwnd = GetHandle(window);
        if (hwnd != 0)
            ApplyNativeToolWindow(hwnd);
    }

    private static void ApplyNativeToolWindow(nint hwnd)
    {
        if (hwnd == 0)
            return;

        try
        {
            var style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            if ((style & WS_EX_TOOLWINDOW) != 0 && (style & WS_EX_APPWINDOW) == 0)
                return;

            var newStyle = (style | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)newStyle);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "反弹窗拦截：设置工具窗口扩展样式失败");
        }
    }

    /// <summary>
    /// Avalonia 的菜单、Tooltip、下拉框都是独立的顶层窗口，主窗口的 WDA 不会自动覆盖它们。
    /// 这里直接枚举本进程的全部顶层窗口并补上 WDA / 工具窗口样式，既能覆盖 PopupRoot，
    /// 也不会漏掉其他由 Avalonia 内部创建的临时窗口。
    /// </summary>
    private static void StartWindowWatcher()
    {
        if (_windowWatcher is not null)
            return;

        _windowWatcher = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _windowWatcher.Tick += (_, _) =>
        {
            HardenAllProcessWindows();
            HealProtectedWindows();
        };
        _windowWatcher.Start();
    }

    private static void HardenAllProcessWindows()
    {
        if (_level < AntiPopupLevel.Enhanced)
            return;

        var currentProcessId = (uint)Environment.ProcessId;

        try
        {
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out var processId);
                if (processId == currentProcessId)
                {
                    ApplyDisplayAffinity(hwnd);

                    if (_level >= AntiPopupLevel.Maximum)
                        ApplyNativeToolWindow(hwnd);
                }

                return true;
            }, 0);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "反弹窗拦截：枚举进程窗口失败");
        }
    }

    /// <summary>
    /// 被保护窗口的自愈：外部程序可能不经过 WM_CLOSE，而是直接 ShowWindow(SW_HIDE)、
    /// SetWindowPos(HWND_BOTTOM / 负坐标) 或禁用窗口。这里每 250ms 检查一次并恢复。
    /// </summary>
    private static void HealProtectedWindows()
    {
        if (_level < AntiPopupLevel.Enhanced || _allowClose)
            return;

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        var now = Environment.TickCount64;

        foreach (var window in desktop.Windows)
        {
            try
            {
                var state = States.GetOrCreateValue(window);
                if (!state.CloseProtected || !window.IsVisible)
                    continue;

                if (now < state.SuppressHealUntil)
                    continue;

                var hwnd = GetHandle(window);
                if (hwnd == 0 || !IsWindow(hwnd))
                    continue;

                var healed = false;

                if (!IsWindowVisible(hwnd))
                {
                    // 外部隐藏成功后，之前为程序主动隐藏保留的放行时间可能还没有过期，
                    // 自愈时必须立刻清掉，否则紧接着的隐藏请求会再次被放行。
                    state.AllowHideUntil = 0;
                    ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                    healed = true;
                    LogBlocked(state, "隐藏");
                }

                if (IsIconic(hwnd))
                {
                    ShowWindow(hwnd, SW_RESTORE);
                    healed = true;
                    LogBlocked(state, "最小化");
                }

                if (!IsWindowEnabled(hwnd))
                {
                    EnableWindow(hwnd, true);
                    healed = true;
                }

                var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                if (window.Topmost && (exStyle & WS_EX_TOPMOST) == 0)
                {
                    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    healed = true;
                }

                if (GetWindowRect(hwnd, out var rect))
                {
                    var width = rect.right - rect.left;
                    var height = rect.bottom - rect.top;
                    var lastWidth = state.LastGoodRect.right - state.LastGoodRect.left;
                    var lastHeight = state.LastGoodRect.bottom - state.LastGoodRect.top;

                    if (!IntersectsVirtualScreen(rect.left, rect.top, width, height))
                    {
                        if (state.HasLastGoodRect)
                        {
                            RestoreWindowRect(hwnd, state);
                            healed = true;
                            LogBlocked(state, "移出屏幕");
                        }
                    }
                    else if (state.HasLastGoodRect && (width <= 32 || height <= 32) &&
                             lastWidth > 32 && lastHeight > 32)
                    {
                        // 有的拦截器不移动窗口，只把它缩成 1x1 / 0x0，让窗口“看起来消失”。
                        RestoreWindowRect(hwnd, state);
                        healed = true;
                        LogBlocked(state, "缩小");
                    }
                    else
                    {
                        state.LastGoodRect = rect;
                        state.HasLastGoodRect = true;
                    }
                }

                if (healed)
                {
                    // 自愈是通过原生 ShowWindow / EnableWindow 恢复的，不会触发 Avalonia 的
                    // IsVisible 属性变化，因此这里要补一次身份刷新与保护重装：否则拦截器
                    // 仍能按旧标题/旧样式再次认出刚恢复的窗口，形成“自愈 → 再拦截”的闪烁循环。
                    RefreshJunkTitle(window, state);
                    ApplyDisplayAffinity(hwnd);

                    if (_level >= AntiPopupLevel.Maximum)
                        ApplyToolWindowDisguise(window, state);

                    state.SuppressHealUntil = now + SuppressHealMilliseconds;
                    Logger.Debug("反弹窗拦截：窗口自愈完成");
                }
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "反弹窗拦截：窗口自愈失败");
            }
        }
    }

    private static void RestoreWindowRect(nint hwnd, HardeningState state)
    {
        SetWindowPos(hwnd, 0, state.LastGoodRect.left, state.LastGoodRect.top,
            state.LastGoodRect.right - state.LastGoodRect.left,
            state.LastGoodRect.bottom - state.LastGoodRect.top,
            SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static bool IntersectsVirtualScreen(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return true;

        var left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var right = left + GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var bottom = top + GetSystemMetrics(SM_CYVIRTUALSCREEN);

        return x < right && x + width > left && y < bottom && y + height > top;
    }

    private static nint GetHandle(TopLevel topLevel)
    {
        try
        {
            return topLevel.TryGetPlatformHandle()?.Handle ?? 0;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "反弹窗拦截：读取窗口原生句柄失败");
            return 0;
        }
    }

    private static string NewJunkTitle() =>
        AntiPopupRandomString.Create(TitleCharset);

    private sealed class HardeningState
    {
        public bool Hardened;
        public bool NativeTitleShieldInstalled;
        public bool ManagedTitleFallbackInstalled;
        public bool AllowNextSetText;
        public string JunkTitle = "";

        public bool CloseProtected;
        public bool ProtectionHookInstalled;
        public bool ProtectionLogged;
        public bool CloseWatcherInstalled;
        public bool ReopenPending;
        public bool WindowClosed;
        public Action? ReopenHandler;
        public long AllowHideUntil;
        public bool AllowNextBottommost;
        public long SuppressHealUntil;
        public int BlockedCount;

        public bool HasLastGoodRect;
        public RECT LastGoodRect;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(nint hWnd, string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(nint hWnd, bool bEnable);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    // GetWindowLongPtrW / SetWindowLongPtrW 只存在于 64 位 user32.dll；
    // 32 位系统上要退回 GetWindowLongW / SetWindowLongW。
    private static nint GetWindowLongPtr(nint hWnd, int nIndex) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : (nint)GetWindowLong32(hWnd, nIndex);

    private static nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong) =>
        IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
            : (nint)SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32());
}

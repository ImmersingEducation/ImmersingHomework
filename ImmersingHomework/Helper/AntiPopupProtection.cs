using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ImmersingHomework.Enums;
using Serilog;

namespace ImmersingHomework.Helper;

/// <summary>
/// 反弹窗拦截：让本软件的窗口不那么容易被“按标题 / 按截屏内容”识别的弹窗拦截工具盯上。
/// </summary>
/// <remarks>
/// <para>
/// 对应 <c>ClassIslandHide</c> 分析文档中的三层处理：
/// </para>
/// <list type="number">
/// <item>基础档：在窗口显示前把原生标题替换成常见软件标题，并吞掉之后的 <c>WM_SETTEXT</c>，
/// 防止程序自己再把真实标题写回原生窗口；</item>
/// <item>进阶档：在基础档之上调用 <c>SetWindowDisplayAffinity</c>，让窗口内容在常见截屏 / 录屏中不可见；</item>
/// <item>强力档：进程名伪装由 <see cref="AntiPopupProcessCamouflage"/> 在进程启动前完成，本类只负责前两层。</item>
/// </list>
/// <para>
/// 只在 Windows 上生效。WDA 不是 DRM，无法阻止拍照、内核采集或 UI Automation。
/// </para>
/// </remarks>
public static class AntiPopupProtection
{
    private const uint WDA_MONITOR = 0x0000_0001;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x0000_0011;

    private const uint WM_SETTEXT = 0x000C;
    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_GETTEXTLENGTH = 0x000E;

    /// <summary>
    /// 随机标题池。使用普通软件的标题而不是乱码，避免“纯随机标题”本身被启发式规则标记。
    /// 不伪装系统关键进程（任务管理器、文件资源管理器等），以免触发安全软件。
    /// </summary>
    private static readonly string[] TitlePool =
    [
        "无标题", "新建文本文档", "设置", "记事本", "计算器", "画图", "照片", "日历",
        "便笺", "天气", "时钟", "录音机", "相机", "地图", "邮件", "商店", "入门", "提示"
    ];

    private static readonly ConditionalWeakTable<Window, HardeningState> States = new();
    private static readonly ILogger Logger = Log.ForContext(typeof(AntiPopupProtection));

    private static AntiPopupLevel _level;
    private static bool _installed;
    private static DispatcherTimer? _windowWatcher;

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
            StartCaptureWatcher();

        Logger.Information("反弹窗拦截已启用: {Level}", level);

        // Install 之前可能已经创建过窗口（例如异常兜底窗口），补一遍。
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var window in desktop.Windows)
                HardenWindow(window);
        }
    }

    private static void HardenWindow(Window window)
    {
        if (_level == AntiPopupLevel.Off || !OperatingSystem.IsWindows())
            return;

        var state = States.GetOrCreateValue(window);
        if (state.Hardened)
            return;

        state.Hardened = true;
        state.JunkTitle = NewJunkTitle();

        ApplyTitleShield(window, state);

        if (_level >= AntiPopupLevel.Enhanced)
            ApplyDisplayAffinity(window);
    }

    /// <summary>
    /// 把原生标题改成普通软件标题，并拦截后续的原生标题写入。
    /// 这里不改 <see cref="Window.Title"/>，程序内部读到的仍是真实标题。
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
            // 先写入垃圾标题，再安装 WndProc 钩子吞掉后续 WM_SETTEXT。
            SetWindowText(hwnd, state.JunkTitle);

            Win32Properties.AddWndProcHookCallback(window, (nint _, uint msg, nint wParam, nint lParam, ref bool handled) =>
            {
                switch (msg)
                {
                    case WM_SETTEXT:
                        // Avalonia 之后若因绑定或代码再次设置 Title，不再落到原生窗口上。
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

            Logger.Debug("反弹窗拦截：已替换窗口原生标题 {Title}", state.JunkTitle);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "反弹窗拦截：设置窗口标题伪装失败");
            ApplyManagedTitleFallback(window, state);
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
    /// Avalonia 的菜单、Tooltip、下拉框都是独立的顶层窗口，主窗口的 WDA 不会自动覆盖它们。
    /// 这里直接枚举本进程的全部顶层窗口并补上 WDA，既能覆盖 PopupRoot，也不会漏掉
    /// 其他由 Avalonia 内部创建的临时窗口。
    /// </summary>
    private static void StartCaptureWatcher()
    {
        if (_windowWatcher is not null)
            return;

        _windowWatcher = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _windowWatcher.Tick += (_, _) => HardenAllProcessWindows();
        _windowWatcher.Start();
    }

    private static void HardenAllProcessWindows()
    {
        var currentProcessId = (uint)Environment.ProcessId;

        try
        {
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out var processId);
                if (processId == currentProcessId)
                    ApplyDisplayAffinity(hwnd);

                return true;
            }, 0);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "反弹窗拦截：枚举进程窗口失败");
        }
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
        TitlePool[RandomNumberGenerator.GetInt32(TitlePool.Length)];

    private sealed class HardeningState
    {
        public bool Hardened;
        public bool ManagedTitleFallbackInstalled;
        public string JunkTitle = "";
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
}

using System;
using System.Reflection;
using Avalonia.Controls;
using Serilog;

namespace ImmersingHomework.Helper;

/// <summary>
/// 让 Windows 托盘图标的左键单击也能弹出菜单。
///
/// Avalonia 12 的 TrayIcon 只在右键时自动弹出菜单，左键只会触发 Clicked 事件，
/// 且没有公开 API 可以主动打开菜单。这里通过反射调用 Win32 托盘实现中
/// 右键使用的同一套菜单弹出逻辑，保证左右键弹出的是同一份原生菜单。
/// 非 Windows 平台没有这一实现，直接跳过。
/// </summary>
internal static class TrayIconLeftClickMenu
{
    private static readonly ILogger Logger = Log.ForContext(typeof(TrayIconLeftClickMenu));

    private static readonly FieldInfo? ImplField =
        typeof(TrayIcon).GetField("_impl", BindingFlags.Instance | BindingFlags.NonPublic);

    private static Type? _cachedImplType;
    private static MethodInfo? _cachedShowMenuMethod;

    public static void Show(TrayIcon trayIcon)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var impl = ImplField?.GetValue(trayIcon);
            if (impl is null)
                return;

            var implType = impl.GetType();
            if (_cachedImplType != implType)
            {
                _cachedImplType = implType;
                _cachedShowMenuMethod = implType.GetMethod(
                    "OnRightClicked", BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_cachedShowMenuMethod is null)
            {
                Logger.Warning("未找到 Avalonia 托盘菜单的内部入口，左键无法弹出菜单");
                return;
            }

            _cachedShowMenuMethod.Invoke(impl, null);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "左键单击托盘图标弹出菜单失败");
        }
    }
}

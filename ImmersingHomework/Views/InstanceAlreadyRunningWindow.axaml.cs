using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Windowing;

namespace ImmersingHomework.Views;

public partial class InstanceAlreadyRunningWindow : FAAppWindow
{
    public InstanceAlreadyRunningWindow()
    {
        InitializeComponent();
    }

    private void ConfirmButton_OnClick(object? sender, RoutedEventArgs e)
    {
        // 本窗口所在分支使用 OnExplicitShutdown，点击“确定”需要显式退出，
        // 否则外部关闭被拦截重开后，正常关闭反而退不掉。
        if (Application.Current is App app)
            app.ExitApplication();
        else
            Close();
    }
}

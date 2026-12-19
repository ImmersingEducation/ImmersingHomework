using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
    /// <summary>
    /// InfoBar 消息区域内最多同时显示的消息条数，超出时自动移除最早的一条
    /// </summary>
    private const int MaxInfoBarCount = 3;

    /// <summary>
    /// 消息未指定显示时长时的默认显示时长
    /// </summary>
    private static readonly TimeSpan DefaultInfoBarDuration = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 消息浮层与下方按钮区之间的间距
    /// </summary>
    private const double InfoBarPanelSpacing = 8;

    /// <summary>
    /// 有消息时消息浮层的外边距，底部留出按钮区的高度和底部外边距使其不遮挡按钮
    /// </summary>
    private Avalonia.Thickness InfoBarPanelMargin =>
        new(0, 0, 0, ButtonBar.Bounds.Height + ButtonBar.Margin.Bottom + InfoBarPanelSpacing);

    /// <summary>
    /// InfoBar 入场动画的起始 Y 偏移，即从上方滑入的距离
    /// </summary>
    private const double InfoBarEnterOffset = -12;

    /// <summary>
    /// InfoBar 出场动画的 X 位移，即向右移出的距离
    /// </summary>
    private const double InfoBarExitOffset = 40;

    /// <summary>
    /// InfoBar 出场动画时长
    /// </summary>
    private static readonly TimeSpan InfoBarExitDuration = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// 在主窗口右下角的 InfoBar 区域显示一条消息
    /// </summary>
    /// <param name="severity">消息级别</param>
    /// <param name="title">消息标题</param>
    /// <param name="message">消息内容，可为空</param>
    /// <param name="duration">
    /// 消息自动关闭前的停留时长，传入 <see cref="TimeSpan.Zero"/> 或负数表示不自动关闭
    /// </param>
    /// <param name="actionButton">可选的操作按钮内容，为空时不显示操作按钮</param>
    public void ShowInfoBar(FAInfoBarSeverity severity, string title, string? message = null,
        TimeSpan? duration = null, Control? actionButton = null)
    {
        var infoBar = new FAInfoBar
        {
            Severity = severity,
            Title = title,
            Message = message,
            IsClosable = true,
            IsOpen = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            // 入场动画改 TranslateTransform.Y，出场动画改 TranslateTransform.X，
            // 需在此显式赋值，否则动画会因主题覆盖 RenderTransform 而失效
            RenderTransform = new TranslateTransform(0, InfoBarEnterOffset)
        };

        if (actionButton is not null)
            infoBar.ActionButton = actionButton;

        infoBar.Closed += (_, _) =>
        {
            InfoBarPanel.Children.Remove(infoBar);
            if (InfoBarPanel.Children.Count == 0)
                InfoBarPanel.Margin = default;
        };

        while (InfoBarPanel.Children.Count >= MaxInfoBarCount)
            InfoBarPanel.Children.RemoveAt(0);

        _logger.Debug("显示 InfoBar 消息: [{Severity}] {Title} {Message}", severity, title, message ?? string.Empty);
        InfoBarPanel.Margin = InfoBarPanelMargin;
        InfoBarPanel.Children.Add(infoBar);
        infoBar.IsOpen = true;

        var timeout = duration ?? DefaultInfoBarDuration;
        if (timeout <= TimeSpan.Zero)
            return;

        var timer = new DispatcherTimer { Interval = timeout };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            // 已被移除的（如超出数量上限）无需再处理
            if (InfoBarPanel.Children.Contains(infoBar))
                FireAndForget(CloseInfoBarAsync(infoBar));
        };
        // 用户提前关闭时无需再等待
        infoBar.Closed += (_, _) => timer.Stop();
        timer.Start();
    }

    /// <summary>
    /// 播放向右移出的动画，动画结束后关闭并销毁该消息
    /// </summary>
    private async Task CloseInfoBarAsync(FAInfoBar infoBar)
    {
        var animation = new Animation
        {
            Duration = InfoBarExitDuration,
            Easing = new CubicEaseIn(),
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0),
                    Setters =
                    {
                        new Setter(Avalonia.Visual.OpacityProperty, 1d),
                        new Setter(TranslateTransform.XProperty, 0d)
                    }
                },
                new KeyFrame
                {
                    Cue = new Cue(1),
                    Setters =
                    {
                        new Setter(Avalonia.Visual.OpacityProperty, 0d),
                        new Setter(TranslateTransform.XProperty, InfoBarExitOffset)
                    }
                }
            }
        };

        await animation.RunAsync(infoBar);
        // 动画结束后真正关闭，Closed 事件会将其从面板移除并释放
        if (InfoBarPanel.Children.Contains(infoBar))
            infoBar.IsOpen = false;
    }

    /// <summary>
    /// 启动一个无需等待的异步操作，并记录未处理的异常
    /// </summary>
    private void FireAndForget(Task task)
    {
        _ = task.ContinueWith(t => _logger.Error(t.Exception, "InfoBar 移出动画执行失败"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// 显示一条普通信息
    /// </summary>
    public void ShowInformation(string title, string? message = null,
        TimeSpan? duration = null, Control? actionButton = null) =>
        ShowInfoBar(FAInfoBarSeverity.Informational, title, message, duration, actionButton);

    /// <summary>
    /// 显示一条成功信息
    /// </summary>
    public void ShowSuccess(string title, string? message = null,
        TimeSpan? duration = null, Control? actionButton = null) =>
        ShowInfoBar(FAInfoBarSeverity.Success, title, message, duration, actionButton);

    /// <summary>
    /// 显示一条警告信息
    /// </summary>
    public void ShowWarning(string title, string? message = null,
        TimeSpan? duration = null, Control? actionButton = null) =>
        ShowInfoBar(FAInfoBarSeverity.Warning, title, message, duration, actionButton);

    /// <summary>
    /// 显示一条错误信息
    /// </summary>
    public void ShowError(string title, string? message = null,
        TimeSpan? duration = null, Control? actionButton = null) =>
        ShowInfoBar(FAInfoBarSeverity.Error, title, message, duration, actionButton);

    /// <summary>
    /// 关闭当前显示的所有 InfoBar 消息
    /// </summary>
    public void ClearInfoBars()
    {
        foreach (var infoBar in InfoBarPanel.Children.OfType<FAInfoBar>())
            FireAndForget(CloseInfoBarAsync(infoBar));
    }

    /// <summary>
    /// 截取过长的作业内容摘要，避免 InfoBar 消息过长
    /// </summary>
    private static string Summarize(string? content, int maxLength = 40) =>
        string.IsNullOrEmpty(content) ? string.Empty
            : content.Length <= maxLength ? content
            : $"{content[..maxLength]}…";
}

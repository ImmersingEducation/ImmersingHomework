using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Enums;
using ImmersingHomework.Services;
using ImmersingHomework.Shared.Models;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
    /// <summary>
    /// 时光机面板的状态
    /// </summary>
    private enum TimeMachineState
    {
        Closed,
        Opened
    }

    /// <summary>
    /// 时光机面板高度占可用高度的比例
    /// </summary>
    private const double TimeMachineContentHeightRatio = 0.28;

    /// <summary>
    /// 时光机面板的最小高度，保证标题、轮盘和操作按钮都能放下
    /// </summary>
    private const double TimeMachineMinHeight = 240;

    /// <summary>
    /// 时光机面板的最大高度
    /// </summary>
    private const double TimeMachineMaxHeight = 280;

    private TimeMachineState _timeMachineState = TimeMachineState.Closed;
    private double _timeMachineContainerHeight;
    private bool _timeMachineLayoutInitialized;
    private readonly TranslateTransform _timeMachinePanelTransform = new();
    private CancellationTokenSource? _timeMachinePanelAnimationCts;

    /// <summary>
    /// 时光机面板滑动时长。
    /// </summary>
    private static readonly TimeSpan TimeMachinePanelSlideDuration = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// 替换/合并正在改变主内容区时，暂时忽略关闭请求，避免动画结果覆盖恢复后的内容。
    /// </summary>
    private bool _isTimeMachineActionInProgress;

    #region 时光机

    /// <summary>
    /// 打开时光机，并载入当前日期的所有作业快照。
    /// 快照由 SnapshotStorageService 按创建时间从早到晚返回，控件内部也会再次排序。
    /// </summary>
    public void OpenTimeMachine()
    {
        // 冻结开关打开时不允许还原作业。
        if (_isFrozen)
        {
            _logger.Debug("作业已冻结，忽略打开时光机");
            return;
        }

        if (_timeMachineState == TimeMachineState.Opened)
            return;

        _logger.Information("打开时光机，日期: {Date}", Date);

        _isTimeMachineActionInProgress = false;
        CancelPreviewTransitions();

        var snapshots = _snapshotStorageService.GetSnapshots(Date);
        TimeMachine.ItemsSource = snapshots;
        TimeMachineSubtitle.Text = $"{Date.Month}月{Date.Day}日 · {snapshots.Count} 个快照";

        // ItemsSource 更新后，控件会保留仍在列表中的选中项；否则自动选中最新快照。
        UpdateTimeMachineSelection(TimeMachine.SelectedSnapshot);
        SetTimeMachineState(TimeMachineState.Opened);
        TimeMachine.Focus();

        // 打开时光机后回到当前选中的快照。当前实际作业一定晚于快照，
        // 因此差异动画使用反向播放，表现时间倒流。
        // 快照通过异步方式加载，优先使用缓存，避免阻塞面板上浮动画。
        _previewedSnapshot = null;
        _previewedSnapshotIndex = -1;
        _ = PreviewTimeMachineSnapshotAsync(TimeMachine.SelectedSnapshot);
    }

    /// <summary>
    /// 关闭时光机，并把主内容区恢复为当前日期实际保存的作业。
    /// </summary>
    public void CloseTimeMachine() => CloseTimeMachine(restoreContent: true);

    /// <summary>
    /// 关闭时光机。
    /// </summary>
    /// <param name="restoreContent">
    /// 是否把主内容区恢复为实际保存的作业。替换/合并完成后内容已经是最终结果，
    /// 此时传入 <see langword="false"/>，避免再闪回旧内容。
    /// </param>
    /// <param name="animateRestore">
    /// 恢复实际保存的作业时是否播放差异动画。直接退出时光机时，从选中的快照
    /// 正向过渡到最新作业；日期切换等场景传入 <see langword="false"/>。
    /// </param>
    private void CloseTimeMachine(bool restoreContent, bool animateRestore = true)
    {
        if (_timeMachineState == TimeMachineState.Closed || _isTimeMachineActionInProgress)
            return;

        CancelPreviewTransitions();

        // 先切换面板状态并开始收起动画，恢复内容的异步加载不会阻塞关闭。
        _previewedSnapshot = null;
        _previewedSnapshotIndex = -1;
        SetTimeMachineState(TimeMachineState.Closed);

        if (restoreContent)
        {
            if (animateRestore)
                StartRestoreHomeworkContentAnimation();
            else
                RestoreCurrentHomeworkContent();
        }
    }

    /// <summary>
    /// 直接退出时光机时，从选中的快照模拟时间前进到当前实际保存的作业。
    /// </summary>
    private void StartRestoreHomeworkContentAnimation()
    {
        _ = RestoreHomeworkContentWithAnimationAsync();
    }

    private async Task RestoreHomeworkContentWithAnimationAsync()
    {
        var snapshot = TimeMachine.SelectedSnapshot;
        if (snapshot is null)
        {
            RestoreCurrentHomeworkContent();
            return;
        }

        var contentVersion = _homeworkContentVersion;

        // 快照与当前作业并行加载；两者都完成后才切换画面，避免异步结果覆盖重新打开的时光机。
        var snapshotTask = LoadSnapshotHomeworkWithLoadingAsync(snapshot.FilePath);
        var currentTask = LoadCurrentHomeworkWithLoadingAsync();
        var snapshotHomework = await snapshotTask;
        var currentHomework = await currentTask ?? new Homework(Date, []);

        if (contentVersion != _homeworkContentVersion ||
            _timeMachineState != TimeMachineState.Closed)
            return;

        if (snapshotHomework is null)
        {
            _logger.Warning("退出时光机时无法加载所选快照: {Snapshot}", snapshot.FilePath);
            ShowHomeworkContentImmediately(currentHomework);
            return;
        }

        // 取消预览后主面板可能停在过渡中间，先对齐到选中快照，
        // 再让快照与当前作业的差异按时间前进方向播放。
        ShowHomeworkContentImmediately(snapshotHomework);
        ShowHomeworkContentWithDiff(currentHomework, reverse: false);
    }

    private void TimeMachineCloseButton_OnClick(object? sender, RoutedEventArgs e) =>
        CloseTimeMachine();

    private void TimeMachineDismissLayer_OnPointerPressed(object? sender, PointerPressedEventArgs e) =>
        CloseTimeMachine();

    private void UpdateTimeMachineSelection(SnapshotInfo? snapshot)
    {
        var hasSnapshot = snapshot is not null;

        TimeMachineMergeButton.IsEnabled = hasSnapshot;
        TimeMachineReplaceButton.IsEnabled = hasSnapshot;

        TimeMachineSelectionText.Text = snapshot is null
            ? "当天暂无作业快照"
            : $"已选择：{snapshot.CreatedAt:yyyy-MM-dd HH:mm:ss}";
    }

    private async void TimeMachineReplaceButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_isTimeMachineActionInProgress)
            return;

        var snapshot = TimeMachine.SelectedSnapshot;
        if (snapshot is null)
            return;

        _isTimeMachineActionInProgress = true;
        try
        {
            // 替换不播放动画：取消尚未完成的预览切换，直接以最终选中的快照为准。
            CancelPreviewTransitions();
            if (_timeMachineState != TimeMachineState.Opened)
                return;

            snapshot = TimeMachine.SelectedSnapshot;
            if (snapshot is null)
                return;

            var snapshotHomework = await LoadSnapshotHomeworkWithLoadingAsync(snapshot.FilePath);
            if (snapshotHomework is null)
            {
                _logger.Warning("加载快照失败: {Snapshot}", snapshot.FilePath);
                ShowError("还原失败", "无法读取所选快照。");
                return;
            }

            var currentHomework = await LoadCurrentHomeworkWithLoadingAsync() ?? new Homework(Date, []);
            currentHomework.HomeworkItems = snapshotHomework.HomeworkItems;

            // 当前作业现在与缓存中的快照共享列表，不能继续复用该缓存对象。
            _snapshotHomeworkCache.Remove(snapshot.FilePath);

            await _storageService.SaveAsync(currentHomework);

            // 替换不播放动画：直接把主内容区同步为替换后的作业。
            ShowHomeworkContentImmediately(currentHomework);
        }
        finally
        {
            _isTimeMachineActionInProgress = false;
        }

        CloseTimeMachine(restoreContent: false);

        _logger.Information("用户选择替换作业内容，快照: {Snapshot}", snapshot.FilePath);
        ShowSuccess("作业已还原",
            $"已替换为 {snapshot.CreatedAt:yyyy-MM-dd HH:mm:ss} 的快照");
    }

    private async void TimeMachineMergeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_isTimeMachineActionInProgress)
            return;

        var snapshot = TimeMachine.SelectedSnapshot;
        if (snapshot is null)
            return;

        _isTimeMachineActionInProgress = true;
        try
        {
            // 合并动画必须从选中的快照开始：取消尚未完成的预览切换，
            // 先把主内容区立即定位到该快照，再正向播放到合并结果。
            CancelPreviewTransitions();
            if (_timeMachineState != TimeMachineState.Opened)
                return;

            snapshot = TimeMachine.SelectedSnapshot;
            if (snapshot is null)
                return;

            var snapshotHomework = await LoadSnapshotHomeworkWithLoadingAsync(snapshot.FilePath);
            if (snapshotHomework is null)
            {
                _logger.Warning("加载快照失败: {Snapshot}", snapshot.FilePath);
                ShowError("还原失败", "无法读取所选快照。");
                return;
            }

            if (!Equals(_previewedSnapshot, snapshot))
            {
                ShowHomeworkContentImmediately(snapshotHomework);
                _previewedSnapshot = snapshot;
                _previewedSnapshotIndex = FindSnapshotIndex(snapshot);
            }

            var currentHomework = await LoadCurrentHomeworkWithLoadingAsync() ?? new Homework(Date, []);
            var mergedHomework = await MergeHomeworkWithSnapshotAsync(snapshotHomework, currentHomework);
            if (mergedHomework is null || _timeMachineState != TimeMachineState.Opened)
                return;

            // 合并结果可能引用快照中的作业项，不能再把该缓存对象用于预览。
            _snapshotHomeworkCache.Remove(snapshot.FilePath);

            // 从选中的快照时间前进到合并结果，新增、删除和编辑的作业项分别播放动画。
            ShowHomeworkContentWithDiff(mergedHomework, reverse: false);
        }
        finally
        {
            _isTimeMachineActionInProgress = false;
        }

        CloseTimeMachine(restoreContent: false);
        ShowSuccess("作业已合并",
            $"已合并 {snapshot.CreatedAt:yyyy-MM-dd HH:mm:ss} 的快照");
    }

    private void SetTimeMachineState(TimeMachineState state)
    {
        if (_timeMachineState == state)
            return;

        _timeMachineState = state;
        _logger.Debug("时光机状态切换为: {State}", state);

        // 关闭时整层不参与命中测试，避免影响主界面
        TimeMachineRoot.IsHitTestVisible = state != TimeMachineState.Closed;

        // 时光机中展示的可能是历史快照，主面板不参与拖拽；
        // 关闭时光机后主面板恢复拖拽排序。
        HomeworkPanel.IsDragModeEnabled = state == TimeMachineState.Closed;

        // 打开时拦截外部点击并关闭时光机
        TimeMachineDismissLayer.IsHitTestVisible = state == TimeMachineState.Opened;

        UpdateTimeMachinePosition();
    }

    private void TimeMachineCanvas_OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var canvasHeight = TimeMachineCanvas.Bounds.Height;
        if (canvasHeight <= 0)
            return;

        _timeMachineContainerHeight = Math.Clamp(
            canvasHeight * TimeMachineContentHeightRatio,
            TimeMachineMinHeight,
            TimeMachineMaxHeight);
        TimeMachinePanel.Height = _timeMachineContainerHeight;
        _timeMachineLayoutInitialized = true;

        // 窗口尺寸变化时不要播放滑动动画：关闭状态直接对齐到画布下方。
        if (_timeMachineState == TimeMachineState.Closed)
        {
            StopTimeMachinePanelAnimation();
            _timeMachinePanelTransform.Y = _timeMachineContainerHeight + 2;
            return;
        }

        UpdateTimeMachinePosition();
    }

    private void UpdateTimeMachinePosition()
    {
        if (!_timeMachineLayoutInitialized)
            return;

        // 面板固定贴住画布底部，通过 RenderTransform.Y 移入/移出可视区域。
        var targetY = _timeMachineState switch
        {
            TimeMachineState.Opened => 0d,
            _ => _timeMachineContainerHeight + 2
        };

        _ = AnimateTimeMachinePanelAsync(targetY);
    }

    private async Task AnimateTimeMachinePanelAsync(double targetY)
    {
        // 取消旧动画会回退到基准值，先记录当前可见位置再取消，避免中途反向时跳变。
        var startY = _timeMachinePanelTransform.Y;
        _timeMachinePanelAnimationCts?.Cancel();
        _timeMachinePanelTransform.Y = startY;

        var cts = new CancellationTokenSource();
        _timeMachinePanelAnimationCts = cts;
        var token = cts.Token;

        try
        {
            if (Math.Abs(startY - targetY) < 0.5)
            {
                _timeMachinePanelTransform.Y = targetY;
                return;
            }

            var animation = new Animation
            {
                Duration = TimeMachinePanelSlideDuration,
                Easing = new CubicEaseOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        Cue = new Cue(0),
                        Setters = { new Setter(TranslateTransform.YProperty, startY) }
                    },
                    new KeyFrame
                    {
                        Cue = new Cue(1),
                        Setters = { new Setter(TranslateTransform.YProperty, targetY) }
                    }
                }
            };

            await animation.RunAsync(TimeMachinePanel, token);
            if (!token.IsCancellationRequested)
                _timeMachinePanelTransform.Y = targetY;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "时光机面板滑动动画失败");
            if (!token.IsCancellationRequested)
                _timeMachinePanelTransform.Y = targetY;
        }
        finally
        {
            if (ReferenceEquals(_timeMachinePanelAnimationCts, cts))
                _timeMachinePanelAnimationCts = null;
            cts.Dispose();
        }
    }

    private void StopTimeMachinePanelAnimation()
    {
        _timeMachinePanelAnimationCts?.Cancel();
    }

    private void RestoreButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _logger.Information("用户点击了还原按钮，打开时光机");
        OpenTimeMachine();
    }

    /// <summary>
    /// 将快照与当前作业合并。返回合并后的作业；用户在冲突对话框中取消时返回
    /// <see langword="null"/>。调用方负责播放合并结果的入场动画。
    /// </summary>
    private async Task<Homework?> MergeHomeworkWithSnapshotAsync(Homework snapshotHomework, Homework currentHomework)
    {
        var conflictIds = _homeworkMergeService.PreprocessHomeworksToMerge(snapshotHomework, currentHomework);

        if (conflictIds.Count == 0)
        {
            var merged = _homeworkMergeService.MergeHomework(snapshotHomework, currentHomework, []);
            _storageService.Save(merged);
            _logger.Information("无冲突，作业已合并");
            return merged;
        }

        var viewer = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 800};
        var panel = new StackPanel { Spacing = 8, Margin = new Avalonia.Thickness(0, 8, 0, 0) };
        viewer.Content = panel;
        var options = new Dictionary<Guid, HomeworkMergeOption>();

        foreach (var guid in conflictIds)
        {
            var snapshotItem = snapshotHomework.GetHomeworkItem(guid);
            var currentItem = currentHomework.GetHomeworkItem(guid);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            row.Children.Add(new TextBlock
            {
                Text = snapshotItem is null ? "无" : $"{snapshotItem.Subject}：{snapshotItem.Content}",
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 180,
                TextWrapping = TextWrapping.Wrap
            });

            var useOldRadio = new RadioButton { Content = "以快照为准", GroupName = $"Conflict-{guid}" };
            var useNewRadio = new RadioButton { Content = "以当前作业为准", GroupName = $"Conflict-{guid}" };
            useOldRadio.IsCheckedChanged += (s, _) =>
            {
                if (s is RadioButton { IsChecked: true })
                    options[guid] = HomeworkMergeOption.UseOld;
            };
            useNewRadio.IsCheckedChanged += (s, _) =>
            {
                if (s is RadioButton { IsChecked: true })
                    options[guid] = HomeworkMergeOption.UseNew;
            };
            if (currentItem is null)
                useOldRadio.IsChecked = true;
            else
                useNewRadio.IsChecked = true;
            row.Children.Add(useOldRadio);
            row.Children.Add(useNewRadio);

            row.Children.Add(new TextBlock
            {
                Text = currentItem is null ? "无" : $"{currentItem.Subject}：{currentItem.Content}",
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 180,
                TextWrapping = TextWrapping.Wrap
            });

            panel.Children.Add(row);
        }

        var dialog = new FAContentDialog
        {
            Title = "解决冲突",
            Content = viewer,
            PrimaryButtonText = "合并",
            CloseButtonText = "取消"
        };

        var result = await dialog.ShowAsync(this);
        if (result != FAContentDialogResult.Primary)
        {
            _logger.Information("用户取消合并");
            return null;
        }

        var mergedHomework = _homeworkMergeService.MergeHomework(snapshotHomework, currentHomework, options);
        _storageService.Save(mergedHomework);
        _logger.Information("作业合并完成");
        return mergedHomework;
    }

    #endregion
}

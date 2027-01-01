using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Enums;
using ImmersingHomework.Shared.Models;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
    /// <summary>
    /// 主抽屉的状态
    /// </summary>
    private enum MainDrawerState
    {
        Closed,
        Opened
    }

    /// <summary>
    /// 主抽屉面板高度占可用高度的比例，0.5 即半模态
    /// </summary>
    private const double MainDrawerContentHeightRatio = 0.5;

    private MainDrawerState _mainDrawerState = MainDrawerState.Closed;
    private double _mainDrawerContainerHeight;
    private bool _mainDrawerLayoutInitialized;

    #region 主抽屉

    /// <summary>
    /// 主抽屉当前关联的作业；<see langword="null"/> 表示新增作业
    /// </summary>
    public HomeworkItem? MainDrawerHomeworkItem { get; private set; }

    /// <summary>
    /// 打开主抽屉。传入作业时抽屉内容绑定该作业，不传表示新增作业。
    /// </summary>
    public void OpenMainDrawer(HomeworkItem? homeworkItem = null)
    {
        // 冻结开关打开时不允许新建或修改作业。按钮本身也会被禁用，
        // 这里再拦截一次，避免通过其它入口绕过。
        if (_isFrozen)
        {
            _logger.Debug("作业已冻结，忽略打开编辑抽屉");
            return;
        }

        CloseTimeMachine();

        MainDrawerHomeworkItem = homeworkItem;
        MainDrawerTitle.Text = homeworkItem is null ? "新增作业" : "编辑作业";
        // DataContext 供后续绑定使用；编辑表单本身通过 LoadHomework 显式填充
        MainDrawerContent.DataContext = homeworkItem;
        MainDrawerEditView.LoadHomework(homeworkItem, Date);
        MainDrawerScrollViewer.Offset = new Avalonia.Vector(0, 0);
        SetMainDrawerState(MainDrawerState.Opened);
        HomeworkPanel.SetEditingItem(MainDrawerHomeworkItem?.Id);
    }

    /// <summary>
    /// 关闭主抽屉。科目和内容都存在且模板参数已填满时自动保存；
    /// 否则放弃本次更改并关闭抽屉。
    /// </summary>
    public void CloseMainDrawer()
    {
        if (_mainDrawerState == MainDrawerState.Closed)
            return;

        if (!MainDrawerEditView.TrySaveIfReady())
            return;

        SetMainDrawerState(MainDrawerState.Closed);
    }

    private void OnMainDrawerHomeworkSaved(Homework homework, HomeworkItem item, bool isNew)
    {
        MainDrawerHomeworkItem = item;
        MainDrawerContent.DataContext = item;
        // 编辑视图已经保存了完整作业，直接复用这份内存数据，避免再读一次磁盘。
        if (homework.Date == Date)
        {
            var changeKind = isNew ? HomeworkChangeKind.Added : HomeworkChangeKind.Edited;
            HomeworkPanel.DisplayHomework(homework, changeKind, item.Id);
        }
        else
        {
            HomeworkPanel.Refresh();
        }

        // 新增作业保存后仍在抽屉中编辑新卡片，同步给重建后的卡片加上描边。
        if (_mainDrawerState == MainDrawerState.Opened)
            HomeworkPanel.SetEditingItem(item.Id);

        ShowSuccess(
            isNew ? "作业已添加" : "作业已修改",
            $"{item.Subject}：{Summarize(item.Content)}");
    }

    private void OnMainDrawerHomeworkDeleted(Homework homework, HomeworkItem item)
    {
        MainDrawerHomeworkItem = null;
        // 编辑视图已经保存了删除后的完整作业，直接复用这份内存数据播放删除动画。
        if (homework.Date == Date)
            HomeworkPanel.DisplayHomework(homework, HomeworkChangeKind.Deleted, item.Id);
        else
            HomeworkPanel.Refresh();

        ShowInfoBar(FAInfoBarSeverity.Informational, "作业已删除",
            $"已删除 {item.Subject} 的作业");
        // 删除后直接关闭抽屉，避免退出时又把表单内容保存回来
        SetMainDrawerState(MainDrawerState.Closed);
    }

    private void DrawerButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_mainDrawerState == MainDrawerState.Opened)
            CloseMainDrawer();
        else
            OpenMainDrawer();
    }

    private void MainDrawerCloseButton_OnClick(object? sender, RoutedEventArgs e) =>
        CloseMainDrawer();

    private void MainDrawerDismissLayer_OnPointerPressed(object? sender, PointerPressedEventArgs e) =>
        CloseMainDrawer();

    private void AddHomeworkButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _logger.Information("用户点击了添加作业按钮，打开主抽屉");
        OpenMainDrawer();
    }

    private void SetMainDrawerState(MainDrawerState state)
    {
        if (_mainDrawerState == state)
            return;

        _mainDrawerState = state;
        _logger.Debug("主抽屉状态切换为: {State}", state);

        if (state == MainDrawerState.Closed)
            HomeworkPanel.SetEditingItem(null);

        // 关闭时整层不参与命中测试，避免影响主界面
        MainDrawerRoot.IsHitTestVisible = state != MainDrawerState.Closed;

        // 打开时拦截外部点击并关闭抽屉
        MainDrawerDismissLayer.IsHitTestVisible = state == MainDrawerState.Opened;

        UpdateMainDrawerPosition();
    }

    private void MainDrawerCanvas_OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var canvasHeight = MainDrawerCanvas.Bounds.Height;
        if (canvasHeight <= 0)
            return;

        _mainDrawerContainerHeight = canvasHeight * MainDrawerContentHeightRatio;
        MainDrawerPanel.Height = _mainDrawerContainerHeight;
        _mainDrawerLayoutInitialized = true;
        UpdateMainDrawerPosition();
    }

    private void UpdateMainDrawerPosition()
    {
        if (!_mainDrawerLayoutInitialized)
            return;

        // Opened 贴底，Closed 整体移到画布下方
        var bottom = _mainDrawerState switch
        {
            MainDrawerState.Opened => 0d,
            _ => -_mainDrawerContainerHeight - 2
        };

        Canvas.SetBottom(MainDrawerPanel, bottom);
    }

    #endregion
}

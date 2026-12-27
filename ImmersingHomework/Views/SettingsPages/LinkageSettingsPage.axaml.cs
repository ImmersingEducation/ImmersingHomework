using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Abstractions;
using ImmersingHomework.Helper;
using ImmersingHomework.Models;
using ImmersingHomework.Shared.Models;
using Serilog;

namespace ImmersingHomework.Views.SettingsPages;

public partial class LinkageSettingsPage : UserControl
{
    private readonly ILogger _logger = Log.ForContext<LinkageSettingsPage>();
    private readonly IClassIslandService _classIslandService;
    private bool _isRefreshing;
    private bool _restartDialogOpen;
    private int _subjectBuildVersion;

    public LinkageSettingsPage(IClassIslandService classIslandService)
    {
        _logger.Debug("LinkageSettingsPage 初始化");
        InitializeComponent();
        _classIslandService = classIslandService;
        AfterSchoolWaitSecondCombobox.PropertyChanged += AfterSchoolWaitSecondCombobox_OnPropertyChanged;
        AfterSchoolWaitSecondCombobox.LostFocus += AfterSchoolWaitSecondCombobox_OnLostFocus;
        this.AttachedToVisualTree += (_, _) =>
        {
            _logger.Debug("LinkageSettingsPage 附加到视觉树，初始化控件状态");
            Refresh();
        };
    }

    public void Refresh()
    {
        _isRefreshing = true;
        try
        {
            NormalizeRemindEnableSubjects();
            ClassIslandSwitch.IsChecked = AppSettings.Instance.EnableClassIslandIPCService.Value;
            TakeoverSubjectsSwitch.IsChecked = AppSettings.Instance.ClassIslandTakeoverSubjects.Value;
            RemindHomeworkAssignmentSwitch.IsChecked = AppSettings.Instance.RemindHomeworkAssignmentAfterClass.Value;
            RemindWhenDoublePeriodToggleSwitch.IsChecked = AppSettings.Instance.RemindWhenDoublePeriod.Value;
            ShowHomeworkAfterSchoolSwitch.IsChecked = AppSettings.Instance.ShowHomeworkAfterSchool.Value;
            AfterSchoolWaitSecondCombobox.Text = AppSettings.Instance.AfterSchoolShowMainWindowWaitSecond.Value.ToString();
            ShowHomeworkBeforeFirstClassNextDaySwitch.IsChecked = AppSettings.Instance.ShowHomeworkBeforeFirstClassNextDay.Value;
        }
        finally
        {
            _isRefreshing = false;
        }

        _ = BuildSubjectCheckWrapPanelAsync();
    }

    private static void NormalizeRemindEnableSubjects()
    {
        var target = AppSettings.Instance.RemindEnableSubjects;
        var normalized = SubjectNameHelper.NormalizeNames(target);
        if (target.SequenceEqual(normalized, StringComparer.Ordinal)) return;

        target.Clear();
        foreach (var name in normalized)
            target.Add(name);
    }

    private async Task BuildSubjectCheckWrapPanelAsync()
    {
        var version = ++_subjectBuildVersion;
        List<string>? subjects;
        try
        {
            subjects = await _classIslandService.GetSubjectsAsync();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "获取 ClassIsland 科目列表失败");
            subjects = null;
        }

        if (version != _subjectBuildVersion) return;

        if (subjects is null || subjects.Count == 0)
        {
            // 服务未连接、获取失败或档案暂时没有科目时仍展示已保存的科目，
            // 避免用户无法查看和修改原有勾选项。
            subjects = AppSettings.Instance.RemindEnableSubjects.ToList();
        }
        else if (_classIslandService.IsConnected)
        {
            // 清理已经不在 ClassIsland 科目列表中的旧名字，避免它们继续作为过滤条件却无法取消勾选。
            var savedSubjects = AppSettings.Instance.RemindEnableSubjects;
            for (var i = savedSubjects.Count - 1; i >= 0; i--)
            {
                if (!subjects.Any(s => SubjectNameHelper.AreSame(s, savedSubjects[i])))
                {
                    _logger.Information("清理已不在 ClassIsland 科目列表中的提醒科目：{Subject}", savedSubjects[i]);
                    savedSubjects.RemoveAt(i);
                }
            }
        }

        void Rebuild()
        {
            if (version != _subjectBuildVersion) return;

            SubjectCheckWrapPanel.Children.Clear();
            foreach (var subject in subjects)
            {
                var subjectName = subject;
                var checkBox = new CheckBox
                {
                    Content = subjectName,
                    IsChecked = AppSettings.Instance.RemindEnableSubjects
                        .Any(s => SubjectNameHelper.AreSame(s, subjectName))
                };
                checkBox.IsCheckedChanged += (_, _) =>
                {
                    if (_isRefreshing) return;
                    if (checkBox.IsChecked == true)
                        AddRemindSubject(subjectName);
                    else
                        RemoveRemindSubject(subjectName);
                };
                SubjectCheckWrapPanel.Children.Add(checkBox);
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            Rebuild();
        else
            Dispatcher.UIThread.Post(Rebuild);
    }

    private static void AddRemindSubject(string name)
    {
        var subjectName = name.Trim();
        if (subjectName.Length == 0) return;

        var subjects = AppSettings.Instance.RemindEnableSubjects;
        if (subjects.Any(s => SubjectNameHelper.AreSame(s, subjectName))) return;
        subjects.Add(subjectName);
    }

    private static void RemoveRemindSubject(string name)
    {
        var subjects = AppSettings.Instance.RemindEnableSubjects;
        for (var i = subjects.Count - 1; i >= 0; i--)
        {
            if (SubjectNameHelper.AreSame(subjects[i], name))
                subjects.RemoveAt(i);
        }
    }

    private async void ClassIslandSwitch_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isRefreshing) return;

        if (_restartDialogOpen)
        {
            _isRefreshing = true;
            try
            {
                ClassIslandSwitch.IsChecked = AppSettings.Instance.EnableClassIslandIPCService.Value;
            }
            finally
            {
                _isRefreshing = false;
            }
            return;
        }

        if (ClassIslandSwitch.IsChecked.HasValue)
        {
            _logger.Information("ClassIsland 联动设置变更: {Value}", ClassIslandSwitch.IsChecked.Value);
            AppSettings.Instance.EnableClassIslandIPCService.Value = ClassIslandSwitch.IsChecked.Value;

            var window = TopLevel.GetTopLevel(this) as Window;
            if (window is null) return;

            _restartDialogOpen = true;
            try
            {
                var dialog = new FAContentDialog
                {
                    Title = "重启软件",
                    Content = "该设置需要重启生效。",
                    PrimaryButtonText = "重启",
                    CloseButtonText = "取消"
                };
                var result = await dialog.ShowAsync(window);
                if (result is FAContentDialogResult.Primary)
                    (Application.Current as App)?.RestartApplication();
            }
            finally
            {
                _restartDialogOpen = false;
            }
        }
    }

    private void TakeoverSubjectsSwitch_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isRefreshing) return;
        if (TakeoverSubjectsSwitch.IsChecked.HasValue)
        {
            _logger.Information("接管科目设置变更: {Value}", TakeoverSubjectsSwitch.IsChecked.Value);
            AppSettings.Instance.ClassIslandTakeoverSubjects.Value = TakeoverSubjectsSwitch.IsChecked.Value;
        }
    }

    private void ShowHomeworkAfterSchoolSwitch_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isRefreshing) return;
        if (ShowHomeworkAfterSchoolSwitch.IsChecked.HasValue)
        {
            _logger.Information("放学后显示作业变更: {Value}", ShowHomeworkAfterSchoolSwitch.IsChecked.Value);
            AppSettings.Instance.ShowHomeworkAfterSchool.Value = ShowHomeworkAfterSchoolSwitch.IsChecked.Value;
        }
    }

    private void AfterSchoolWaitSecondCombobox_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing) return;
        _logger.Debug("放学后显示主界面等待时间选择变更事件触发");
        ApplyAfterSchoolWaitSeconds(resetOnInvalid: false);
    }

    private void AfterSchoolWaitSecondCombobox_OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != FAComboBox.TextProperty || _isRefreshing) return;
        ApplyAfterSchoolWaitSeconds(resetOnInvalid: false);
    }

    private void AfterSchoolWaitSecondCombobox_OnLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_isRefreshing) return;
        ApplyAfterSchoolWaitSeconds(resetOnInvalid: true);
    }

    private void ApplyAfterSchoolWaitSeconds(bool resetOnInvalid)
    {
        var text = AfterSchoolWaitSecondCombobox.Text?.Trim();
        if (int.TryParse(text, out var seconds)
            && seconds >= AppSettings.MinAfterSchoolWaitSeconds
            && seconds <= AppSettings.MaxAfterSchoolWaitSeconds)
        {
            if (AppSettings.Instance.AfterSchoolShowMainWindowWaitSecond.Value != seconds)
            {
                _logger.Information("放学后显示主界面等待时间变更: {Seconds} 秒", seconds);
                AppSettings.Instance.AfterSchoolShowMainWindowWaitSecond.Value = seconds;
            }
            return;
        }

        if (!resetOnInvalid) return;

        var fallback = AppSettings.Instance.AfterSchoolShowMainWindowWaitSecond.Value;
        _logger.Debug("放学后显示主界面等待时间无效，恢复为 {Seconds} 秒", fallback);
        _isRefreshing = true;
        try
        {
            AfterSchoolWaitSecondCombobox.Text = fallback.ToString();
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ShowHomeworkBeforeFirstClassNextDaySwitch_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isRefreshing) return;
        if (ShowHomeworkBeforeFirstClassNextDaySwitch.IsChecked.HasValue)
        {
            _logger.Information("次日第一节课前显示作业变更: {Value}", ShowHomeworkBeforeFirstClassNextDaySwitch.IsChecked.Value);
            AppSettings.Instance.ShowHomeworkBeforeFirstClassNextDay.Value = ShowHomeworkBeforeFirstClassNextDaySwitch.IsChecked.Value;
        }
    }

    private void RemindHomeworkAssignmentSwitch_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isRefreshing) return;
        if (RemindHomeworkAssignmentSwitch.IsChecked.HasValue)
        {
            _logger.Information("课后提醒布置作业设置项变更：{Value}", RemindHomeworkAssignmentSwitch.IsChecked.Value);
            AppSettings.Instance.RemindHomeworkAssignmentAfterClass.Value = RemindHomeworkAssignmentSwitch.IsChecked.Value;
        }
    }

    private void RemindWhenDoublePeriodToggleSwitch_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isRefreshing) return;
        if (RemindWhenDoublePeriodToggleSwitch.IsChecked.HasValue)
        {
            _logger.Information("连堂提醒设置项变更：{Value}", RemindWhenDoublePeriodToggleSwitch.IsChecked.Value);
            AppSettings.Instance.RemindWhenDoublePeriod.Value = RemindWhenDoublePeriodToggleSwitch.IsChecked.Value;
        }
    }
}

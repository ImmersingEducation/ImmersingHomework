using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using ClassIsland.Shared.IPC;
using ClassIsland.Shared.IPC.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using dotnetCampus.Ipc.CompilerServices.GeneratedProxies;
using ImmersingHomework.Abstractions;
using ImmersingHomework.Models;
using ImmersingHomework.Shared.Models;
using Serilog;

namespace ImmersingHomework.Services;

public class ClassIslandService : IClassIslandService
{
    private readonly ILogger _logger = Log.ForContext<ClassIslandService>();
    private readonly IpcClient _client = new();
    private bool _initialized;

    public bool Initialized => _initialized;
    
    public void Initialize()
    {
        if (_initialized)
        {
            _logger.Information("ClassIsland 服务已初始化，跳过重复初始化");
            return;
        }

        _initialized = true;
        _logger.Information("正在初始化 ClassIsland 服务，注册通知处理程序");

        _client.JsonIpcProvider.AddNotifyHandler(IpcRoutedNotifyIds.OnBreakingTimeNotifyId, () =>
        {
            if (!AppSettings.Instance.RemindHomeworkAssignmentAfterClass.Value) return;

            var lessonsService = _client.Provider.CreateIpcProxy<IPublicLessonsService>(_client.PeerProxy);
            var previousSubject = GetPreviousClassSubject();
            if (previousSubject is null) return;

            // 指定提醒科目：列表为空表示不限制；勾选后只提醒勾选的科目
            var enabledSubjects = AppSettings.Instance.RemindEnableSubjects;
            var hasSubjectFilter = enabledSubjects.Any(s => !string.IsNullOrWhiteSpace(s));
            if (hasSubjectFilter
                && !enabledSubjects.Any(s => IsSameSubjectName(s, previousSubject.Name))) return;

            // 连堂：Subject 未重写 Equals，且 IPC 每次返回新实例，只能按名称判断
            var nextSubject = lessonsService.NextClassSubject;
            if (!AppSettings.Instance.RemindWhenDoublePeriod.Value
                && nextSubject is not null
                && IsSameSubjectName(previousSubject.Name, nextSubject.Name)) return;

            _logger.Information("收到课间通知（OnBreakingTime），上一节课：{Subject}", previousSubject.Name);
            RemindHomeworkAssignmentAfterClass();
        });
        _client.JsonIpcProvider.AddNotifyHandler(IpcRoutedNotifyIds.OnAfterSchoolNotifyId, async () =>
        {
            if (!AppSettings.Instance.ShowHomeworkAfterSchool.Value) return;
            var waitSeconds = AppSettings.Instance.AfterSchoolShowMainWindowWaitSecond.Value;
            _logger.Information("收到放学通知（OnAfterSchool），{WaitSeconds} 秒后显示主界面", waitSeconds);
            await ShowHomeworkAfterSchool(waitSeconds);
        });
        _client.JsonIpcProvider.AddNotifyHandler(IpcRoutedNotifyIds.OnClassNotifyId, () =>
        {
            if (!AppSettings.Instance.ShowHomeworkBeforeFirstClassNextDay.Value) return;
            _logger.Information("收到上课通知（OnClass）");
            CloseHomeworkOnFirstClass();
        });
        
        Connect();
    }

    private void CloseHomeworkOnFirstClass()
    {
        var lessonsService = _client.Provider.CreateIpcProxy<IPublicLessonsService>(_client.PeerProxy);
        var firstClassLayoutItem = GetCurrentTimeLayout(lessonsService)?.Layouts
            .FirstOrDefault(i => i.TimeType == 0);
        if (firstClassLayoutItem is null)
        {
            _logger.Warning("未找到第一节课的时间布局项，无法判断上课时间");
            return;
        }
        var span = DateTime.Now - DateTime.Today;
        if (firstClassLayoutItem.StartTime <= span && span <= firstClassLayoutItem.EndTime)
        {
            _logger.Information("当前处于第一节课时间段（{StartTime} - {EndTime}），隐藏主界面",
                firstClassLayoutItem.StartTime, firstClassLayoutItem.EndTime);
            // IPC 回调运行在后台线程，操作窗口前必须切回 UI 线程
            Dispatcher.UIThread.Post(() => ((App?)Application.Current)?.HideMainWindow());
        }
    }

    private async Task ShowHomeworkAfterSchool(int waitSeconds)
    {
        await Task.Delay(waitSeconds * 1000);
        // IPC 回调运行在后台线程，await 之后也不保证回到 UI 线程，操作窗口前必须切回 UI 线程
        Dispatcher.UIThread.Post(() =>
        {
            var app = (App?)Application.Current;
            app?.ShowMainWindow();
            _logger.Information("放学后已触发显示主界面");
        });
    }

    private void RemindHomeworkAssignmentAfterClass()
    {
        // 是否连堂已在通知处理程序中统一判断，这里不要重复判断
        (Application.Current as App)?.OpenHomeworkAssignmentRemindWindow();
    }

    public List<string> GetSubjects()
    {
        if (!_initialized)
        {
            _logger.Warning("ClassIsland 服务尚未初始化，无法获取科目列表");
            return new List<string>();
        }
        
        var profileService = _client.Provider.CreateIpcProxy<IPublicProfileService>(_client.PeerProxy);
        var subjects = profileService.Profile.Subjects
            .Select(s => s.Value.Name?.Trim() ?? string.Empty)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _logger.Information("获取到 {Count} 个科目", subjects.Count);
        return subjects;
    }

    public bool IsCurrentTimeBeforeFirstClass()
    {
        if (!_initialized)
        {
            _logger.Warning("ClassIsland 服务尚未初始化，无法判断当前时间是否在第一节课前");
            return false;
        }
        
        var lessonsService = _client.Provider.CreateIpcProxy<IPublicLessonsService>(_client.PeerProxy);
        var firstClassLayoutItem = GetCurrentTimeLayout(lessonsService)?.Layouts
            .FirstOrDefault(i => i.TimeType == 0);
        if (firstClassLayoutItem is null)
        {
            _logger.Warning("未找到第一节课的时间布局项，无法判断当前时间是否在第一节课前");
            return false;
        }
        var span = DateTime.Now - DateTime.Today;
        var result = firstClassLayoutItem.StartTime > span;
        _logger.Information("判断当前时间是否在第一节课前：{Result}（当前时间 {Current}，第一节课开始时间 {StartTime}）",
            result, span, firstClassLayoutItem.StartTime);
        return result;
    }

    /// <summary>
    /// 通过 Profile 获取当前课表对应的时间表。
    /// </summary>
    /// <remarks>
    /// <see cref="ClassPlan.TimeLayout"/> 是只读计算属性，且被标记为 System.Text.Json 的
    /// <c>JsonIgnore</c>；IPC 使用 Newtonsoft.Json 序列化，反序列化后该属性可能为 null，
    /// 因此统一从 <see cref="Profile.TimeLayouts"/> 获取。
    /// </remarks>
    private TimeLayout? GetCurrentTimeLayout(IPublicLessonsService lessonsService)
    {
        var currentPlan = lessonsService.CurrentClassPlan;
        if (currentPlan is null) return null;

        var profileService = _client.Provider.CreateIpcProxy<IPublicProfileService>(_client.PeerProxy);
        return profileService.Profile.TimeLayouts.TryGetValue(currentPlan.TimeLayoutId, out var layout)
            ? layout
            : null;
    }

    private static bool IsSameSubjectName(string? left, string? right)
    {
        var leftName = left?.Trim();
        var rightName = right?.Trim();
        return !string.IsNullOrEmpty(leftName)
               && !string.IsNullOrEmpty(rightName)
               && string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase);
    }

    public Subject? GetPreviousClassSubject()
    {
        if (!_initialized)
        {
            _logger.Warning("ClassIsland 服务尚未初始化，无法获取上一节课科目");
            return null;
        }

        var lessonsService = _client.Provider.CreateIpcProxy<IPublicLessonsService>(_client.PeerProxy);
        var profileService = _client.Provider.CreateIpcProxy<IPublicProfileService>(_client.PeerProxy);

        var currentPlan = lessonsService.CurrentClassPlan;
        if (currentPlan is null)
        {
            _logger.Warning("未加载课表，无法获取上一节课科目");
            return null;
        }

        var profile = profileService.Profile;
        if (!profile.TimeLayouts.TryGetValue(currentPlan.TimeLayoutId, out var layout) || layout is null)
        {
            _logger.Warning("未找到当前课表对应的时间表，无法获取上一节课科目");
            return null;
        }

        var layouts = layout.Layouts;
        var boundary = lessonsService.CurrentSelectedIndex >= 0
            ? lessonsService.CurrentTimeLayoutItem.StartTime
            : DateTime.Now.TimeOfDay;

        var prevIndex = -1;
        for (var i = layouts.Count - 1; i >= 0; i--)
        {
            if (layouts[i].TimeType == 0 && layouts[i].EndTime <= boundary)
            {
                prevIndex = i;
                break;
            }
        }

        if (prevIndex < 0)
        {
            _logger.Information("今天没有上一节课");
            return null;
        }

        var classIndex = -1;
        for (var i = 0; i <= prevIndex; i++)
        {
            if (layouts[i].TimeType == 0)
            {
                classIndex++;
            }
        }

        if (classIndex < 0 || classIndex >= currentPlan.Classes.Count)
        {
            _logger.Warning("上一节课索引超出课程范围，无法获取科目");
            return null;
        }

        var subjectId = currentPlan.Classes[classIndex].SubjectId;
        if (subjectId == Guid.Empty)
        {
            _logger.Information("上一节课未定义科目");
            return null;
        }

        profile.Subjects.TryGetValue(subjectId, out var subject);
        _logger.Information("获取到上一节课科目：{Subject}", subject?.Name);
        return subject;
    }

    private async void Connect()
    {
        try
        {
            _logger.Information("正在连接 ClassIsland IPC 服务");
            await _client.Connect();
            _logger.Information("ClassIsland IPC 服务连接成功");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "连接 ClassIsland IPC 服务失败");
        }
    }
}
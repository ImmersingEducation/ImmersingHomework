using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using ClassIsland.Shared.IPC;
using ClassIsland.Shared.IPC.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using dotnetCampus.Ipc.CompilerServices.GeneratedProxies;
using ImmersingHomework.Abstractions;
using ImmersingHomework.Helper;
using ImmersingHomework.Models;
using ImmersingHomework.Shared.Models;
using Serilog;

namespace ImmersingHomework.Services;

public class ClassIslandService : IClassIslandService
{
    private readonly ILogger _logger = Log.ForContext<ClassIslandService>();
    private readonly IpcClient _client = new();
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly object _afterSchoolCtsLock = new();
    private CancellationTokenSource? _afterSchoolShowCts;
    private bool _initialized;

    private sealed record LessonContext(
        IPublicLessonsService Lessons,
        Profile Profile,
        ClassPlan Plan,
        TimeLayout Layout);

    public bool Initialized => _initialized;

    public bool IsConnected => _client.PeerProxy is not null;

    public async Task InitializeAsync()
    {
        await _initLock.WaitAsync();
        try
        {
            if (!_initialized)
            {
                _logger.Information("正在初始化 ClassIsland 服务，注册通知处理程序");
                RegisterNotifyHandlers();
                _initialized = true;
            }
            else
            {
                _logger.Information("ClassIsland 服务已初始化，跳过重复注册通知处理程序");
            }
        }
        finally
        {
            _initLock.Release();
        }

        await EnsureConnectedAsync();
    }

    private void RegisterNotifyHandlers()
    {
        _client.JsonIpcProvider.AddNotifyHandler(IpcRoutedNotifyIds.OnBreakingTimeNotifyId, () =>
        {
            try
            {
                HandleBreakingTime();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "处理课间通知（OnBreakingTime）失败");
            }
        });
        _client.JsonIpcProvider.AddNotifyHandler(IpcRoutedNotifyIds.OnAfterSchoolNotifyId, async () =>
        {
            try
            {
                if (!AppSettings.Instance.ShowHomeworkAfterSchool.Value) return;
                var waitSeconds = Math.Clamp(
                    AppSettings.Instance.AfterSchoolShowMainWindowWaitSecond.Value,
                    AppSettings.MinAfterSchoolWaitSeconds,
                    AppSettings.MaxAfterSchoolWaitSeconds);
                _logger.Information("收到放学通知（OnAfterSchool），{WaitSeconds} 秒后显示主界面", waitSeconds);
                await ShowHomeworkAfterSchool(waitSeconds);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "处理放学通知（OnAfterSchool）失败");
            }
        });
        _client.JsonIpcProvider.AddNotifyHandler(IpcRoutedNotifyIds.OnClassNotifyId, () =>
        {
            try
            {
                if (!AppSettings.Instance.ShowHomeworkBeforeFirstClassNextDay.Value) return;
                _logger.Information("收到上课通知（OnClass）");
                CloseHomeworkOnFirstClass();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "处理上课通知（OnClass）失败");
            }
        });
    }

    private async Task EnsureConnectedAsync()
    {
        if (IsConnected) return;

        await _connectLock.WaitAsync();
        try
        {
            if (IsConnected) return;

            _logger.Information("正在连接 ClassIsland IPC 服务");
            await _client.Connect();
            _logger.Information("ClassIsland IPC 服务连接成功");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "连接 ClassIsland IPC 服务失败");
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private void HandleBreakingTime()
    {
        if (!AppSettings.Instance.RemindHomeworkAssignmentAfterClass.Value) return;

        var context = TryGetLessonContext();
        if (context is null) return;

        var previousSubject = GetPreviousClassSubject(context);
        if (previousSubject is null) return;

        // 指定提醒科目：列表为空表示不限制；勾选后只提醒勾选的科目
        var enabledSubjects = AppSettings.Instance.RemindEnableSubjects;
        var hasSubjectFilter = enabledSubjects.Any(s => !string.IsNullOrWhiteSpace(s));
        if (hasSubjectFilter
            && !enabledSubjects.Any(s => SubjectNameHelper.AreSame(s, previousSubject.Name))) return;

        // 连堂：Subject 未重写 Equals，且 IPC 每次返回新实例，只能按名称判断。
        // NextClassSubject 在没有下一节课时返回 Subject.Fallback，而不是 null。
        var nextSubject = context.Lessons.NextClassSubject;
        if (!AppSettings.Instance.RemindWhenDoublePeriod.Value
            && HasNextClass(context.Lessons, nextSubject)
            && SubjectNameHelper.AreSame(previousSubject.Name, nextSubject?.Name)) return;

        _logger.Information("收到课间通知（OnBreakingTime），上一节课：{Subject}", previousSubject.Name);
        RemindHomeworkAssignmentAfterClass();
    }

    private static bool HasNextClass(IPublicLessonsService lessonsService, Subject? nextSubject)
    {
        var nextLayoutItem = lessonsService.NextClassTimeLayoutItem;
        if (nextLayoutItem is null
            || (nextLayoutItem.StartTime == TimeSpan.Zero && nextLayoutItem.EndTime == TimeSpan.Zero))
            return false;

        var nextName = nextSubject?.Name?.Trim();
        if (string.IsNullOrEmpty(nextName)) return false;

        return !string.Equals(nextName, Subject.Fallback.Name, StringComparison.Ordinal);
    }

    private void CloseHomeworkOnFirstClass()
    {
        var context = TryGetLessonContext();
        if (context is null) return;

        var firstClassLayoutItem = GetEnabledClassSlots(context.Plan, context.Layout)
            .FirstOrDefault().Item;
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
            CancelPendingAfterSchoolShow();
            // IPC 回调运行在后台线程，操作窗口前必须切回 UI 线程
            Dispatcher.UIThread.Post(() => ((App?)Application.Current)?.HideMainWindow());
        }
    }

    private async Task ShowHomeworkAfterSchool(int waitSeconds)
    {
        CancellationTokenSource cts;
        lock (_afterSchoolCtsLock)
        {
            _afterSchoolShowCts?.Cancel();
            cts = new CancellationTokenSource();
            _afterSchoolShowCts = cts;
        }

        var cancelled = false;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cts.Token);
            cancelled = cts.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            lock (_afterSchoolCtsLock)
            {
                if (ReferenceEquals(_afterSchoolShowCts, cts))
                    _afterSchoolShowCts = null;
            }
            cts.Dispose();
        }

        if (cancelled) return;

        // IPC 回调运行在后台线程，await 之后也不保证回到 UI 线程，操作窗口前必须切回 UI 线程
        Dispatcher.UIThread.Post(() =>
        {
            var app = (App?)Application.Current;
            app?.ShowMainWindow();
            _logger.Information("放学后已触发显示主界面");
        });
    }

    private void CancelPendingAfterSchoolShow()
    {
        lock (_afterSchoolCtsLock)
        {
            _afterSchoolShowCts?.Cancel();
            _afterSchoolShowCts = null;
        }
    }

    private void RemindHomeworkAssignmentAfterClass()
    {
        // 是否连堂已在通知处理程序中统一判断，这里不要重复判断
        (Application.Current as App)?.OpenHomeworkAssignmentRemindWindow();
    }

    public List<string> GetSubjects()
    {
        return LoadSubjects() ?? [];
    }

    public Task<List<string>?> GetSubjectsAsync()
    {
        return Task.Run(LoadSubjects);
    }

    private List<string>? LoadSubjects()
    {
        if (!_initialized || !IsConnected)
        {
            _logger.Warning("ClassIsland 服务尚未连接，无法获取科目列表");
            return null;
        }

        try
        {
            var peerProxy = _client.PeerProxy;
            if (peerProxy is null) return null;

            var profileService = _client.Provider.CreateIpcProxy<IPublicProfileService>(peerProxy);
            var profile = profileService.Profile;
            if (profile is null)
            {
                _logger.Warning("ClassIsland 档案为空，无法获取科目列表");
                return null;
            }

            var subjects = profile.Subjects
                .Select(s => s.Value?.Name?.Trim() ?? string.Empty)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _logger.Information("获取到 {Count} 个科目", subjects.Count);
            return subjects;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "获取 ClassIsland 科目列表失败");
            return null;
        }
    }

    public bool IsCurrentTimeBeforeFirstClass()
    {
        var context = TryGetLessonContext();
        if (context is null) return false;

        var firstClassLayoutItem = GetEnabledClassSlots(context.Plan, context.Layout)
            .FirstOrDefault().Item;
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
    private LessonContext? TryGetLessonContext()
    {
        if (!_initialized || !IsConnected)
        {
            _logger.Warning("ClassIsland 服务尚未连接，无法获取当前课表信息");
            return null;
        }

        try
        {
            var peerProxy = _client.PeerProxy;
            if (peerProxy is null) return null;

            var lessonsService = _client.Provider.CreateIpcProxy<IPublicLessonsService>(peerProxy);
            var currentPlan = lessonsService.CurrentClassPlan;
            if (currentPlan is null)
            {
                _logger.Warning("未加载课表，无法获取当前课表信息");
                return null;
            }

            var profileService = _client.Provider.CreateIpcProxy<IPublicProfileService>(peerProxy);
            var profile = profileService.Profile;
            if (profile is null)
            {
                _logger.Warning("ClassIsland 档案为空，无法获取当前课表信息");
                return null;
            }

            if (!profile.TimeLayouts.TryGetValue(currentPlan.TimeLayoutId, out var layout) || layout is null)
            {
                _logger.Warning("未找到当前课表对应的时间表");
                return null;
            }

            return new LessonContext(lessonsService, profile, currentPlan, layout);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "获取当前课表信息失败");
            return null;
        }
    }

    /// <summary>
    /// 按时间表顺序取出启用中的课程时间点，并关联到对应的课程信息。
    /// 被禁用（<see cref="ClassInfo.IsEnabled"/> 为 false）的课程不参与第一节课和上一节课判断。
    /// </summary>
    private static List<(TimeLayoutItem Item, ClassInfo? Info)> GetEnabledClassSlots(
        ClassPlan plan, TimeLayout layout)
    {
        var slots = new List<(TimeLayoutItem Item, ClassInfo? Info)>();
        var classIndex = 0;
        foreach (var item in layout.Layouts)
        {
            if (item.TimeType != 0) continue;

            var info = classIndex < plan.Classes.Count ? plan.Classes[classIndex] : null;
            if (info is null || info.IsEnabled)
                slots.Add((item, info));
            classIndex++;
        }
        return slots;
    }

    public Subject? GetPreviousClassSubject()
    {
        var context = TryGetLessonContext();
        return context is null ? null : GetPreviousClassSubject(context);
    }

    private Subject? GetPreviousClassSubject(LessonContext context)
    {
        var slots = GetEnabledClassSlots(context.Plan, context.Layout);
        var currentLayoutItem = context.Lessons.CurrentTimeLayoutItem;
        var boundary = context.Lessons.CurrentSelectedIndex >= 0 && currentLayoutItem is not null
            ? currentLayoutItem.StartTime
            : DateTime.Now.TimeOfDay;

        (TimeLayoutItem Item, ClassInfo? Info) previous = default;
        var foundPrevious = false;
        for (var i = slots.Count - 1; i >= 0; i--)
        {
            if (slots[i].Item.EndTime <= boundary)
            {
                previous = slots[i];
                foundPrevious = true;
                break;
            }
        }

        if (!foundPrevious)
        {
            _logger.Information("今天没有上一节课");
            return null;
        }

        var classInfo = previous.Info;
        if (classInfo is null)
        {
            _logger.Warning("上一节课索引超出课程范围，无法获取科目");
            return null;
        }

        var subjectId = classInfo.SubjectId;
        if (subjectId == Guid.Empty)
        {
            _logger.Information("上一节课未定义科目");
            return null;
        }

        if (!context.Profile.Subjects.TryGetValue(subjectId, out var subject) || subject is null)
        {
            _logger.Warning("未在档案中找到上一节课对应的科目：{SubjectId}", subjectId);
            return null;
        }

        _logger.Information("获取到上一节课科目：{Subject}", subject.Name);
        return subject;
    }
}

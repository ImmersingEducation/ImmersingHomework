using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Windowing;
using ImmersingHomework.Abstractions;
using ImmersingHomework.Models;
using ImmersingHomework.Shared.Models;
using Serilog;

namespace ImmersingHomework.Views;

public partial class DebugWindow : FAAppWindow
{
    private readonly ILogger _logger = Log.ForContext<DebugWindow>();
    private readonly IHomeworkStorageService _homeworkStorageService;
    private readonly List<Window> _previewWindows = [];

    public DebugWindow(IHomeworkStorageService homeworkStorageService)
    {
        _homeworkStorageService = homeworkStorageService;
        InitializeComponent();

        DatePicker.SelectedDate = DateTimeOffset.Now.Date;
        RefreshCrashModeText();
        UpdateMemoryStatus("Debug 控制台已就绪");
    }

    private DateOnly SelectedDate
    {
        get
        {
            var selected = DatePicker.SelectedDate ?? DateTimeOffset.Now;
            return DateOnly.FromDateTime(selected.Date);
        }
    }

    private void SetStatus(string message)
    {
        StatusTextBlock.Text = $"[{DateTime.Now:HH:mm:ss}] {message}";
    }

    private void RefreshCrashModeText()
    {
        CrashModeTextBlock.Text = "模拟的异常会经过应用全局异常处理器；Debug 构建下会打开异常处理窗口。";
    }

    private void UpdateMemoryStatus(string prefix)
    {
        var memory = GC.GetTotalMemory(false) / 1024d / 1024d;
        StatusTextBlock.Text = $"[{DateTime.Now:HH:mm:ss}] {prefix}，当前托管内存约 {memory:F1} MB";
    }

    private App? CurrentApp => Application.Current as App;

    private void UseToday_OnClick(object? sender, RoutedEventArgs e)
    {
        DatePicker.SelectedDate = DateTimeOffset.Now.Date;
        SetStatus($"日期已重置为今天（{SelectedDate:yyyy-MM-dd}）");
    }

    private void LaunchMainWindow_OnClick(object? sender, RoutedEventArgs e)
    {
        var date = SelectedDate;
        _logger.Information("Debug：启动主界面，日期: {Date}", date);
        CurrentApp?.ShowMainWindowForDate(date);
        SetStatus($"已启动主界面，日期 {date:yyyy-MM-dd}");
    }

    private void GenerateTestHomework_OnClick(object? sender, RoutedEventArgs e)
    {
        var date = SelectedDate;
        var homework = BuildTestHomework(date);
        _homeworkStorageService.Save(homework);
        _logger.Information("Debug：已为 {Date} 构造测试作业，共 {Count} 项", date, homework.HomeworkItems.Count);
        SetStatus($"已为 {date:yyyy-MM-dd} 写入 {homework.HomeworkItems.Count} 条测试作业");
    }

    private static Homework BuildTestHomework(DateOnly date)
    {
        var subjects = AppSettings.Instance.Subjects
            .Where(subject => !string.IsNullOrWhiteSpace(subject))
            .Select(subject => subject.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToList();
        if (subjects.Count == 0)
            subjects = ["语文", "数学", "英语", "物理", "化学", "生物", "政治", "历史"];

        var tags = AppSettings.Instance.Tags.ToList();
        if (tags.Count == 0)
        {
            tags =
            [
                new TagModel { Name = "重点" },
                new TagModel { Name = "测试" },
                new TagModel { Name = "选做" }
            ];
        }

        string[] templates =
        [
            "完成练习册对应章节",
            "订正试卷错题并整理到错题本",
            "背诵并默写重点段落",
            "准备下节课的小组展示提纲",
            "完成课后习题第 1-5 题",
            "整理课堂笔记，标注仍有疑问的地方",
            "预习下一节内容并完成导学案"
        ];

        var random = new Random(date.DayNumber * 397 + 17);
        var homework = new Homework(date, []);
        for (var subjectIndex = 0; subjectIndex < subjects.Count; subjectIndex++)
        {
            var subject = subjects[subjectIndex];
            var itemCount = random.Next(2, 5);
            for (var itemIndex = 0; itemIndex < itemCount; itemIndex++)
            {
                var content = templates[random.Next(templates.Length)];
                if (itemIndex == 0 && subjectIndex == 0)
                {
                    content += "\n这是一条较长的测试作业内容，用于检查卡片换行、布局与自动滚动表现。"
                               + "请确认在较长文本下作业卡片仍能完整显示且不会溢出。";
                }
                else if (itemIndex == 1)
                {
                    content += $"（第 {subjectIndex + 1} 科第 {itemIndex + 1} 项）";
                }

                var itemTags = new List<TagModel>();
                var tagCount = random.Next(0, Math.Min(3, tags.Count) + 1);
                for (var i = 0; i < tagCount; i++)
                {
                    var tag = tags[random.Next(tags.Count)];
                    if (itemTags.All(existing => existing.Name != tag.Name))
                        itemTags.Add(tag);
                }

                var item = new HomeworkItem(subject, content, itemTags);
                homework.AddHomeworkItem(item, subjects);
            }
        }

        return homework;
    }

    private void OpenSettings_OnClick(object? sender, RoutedEventArgs e)
    {
        CurrentApp?.OpenSettingsWindow();
        SetStatus("已打开设置窗口");
    }

    private void OpenWelcome_OnClick(object? sender, RoutedEventArgs e)
    {
        CurrentApp?.OpenWelcomeWindowPreview();
        SetStatus("已打开欢迎向导");
    }

    private void OpenMultiInstance_OnClick(object? sender, RoutedEventArgs e)
    {
        ShowPreviewWindow(new InstanceAlreadyRunningWindow());
        SetStatus("已打开多实例提示窗口");
    }

    private void OpenRemind_OnClick(object? sender, RoutedEventArgs e)
    {
        CurrentApp?.OpenHomeworkAssignmentRemindWindow();
        SetStatus("已打开作业布置提醒窗口");
    }

    private void OpenException_OnClick(object? sender, RoutedEventArgs e)
    {
        var stackTrace = "这是由 Debug 控制台打开的测试异常窗口。\n\n"
                         + new InvalidOperationException("模拟异常：用于预览异常窗口").ToString();
        ShowPreviewWindow(new ExceptionWindow(stackTrace));
        SetStatus("已打开异常窗口");
    }

    private void ShowFloating_OnClick(object? sender, RoutedEventArgs e)
    {
        CurrentApp?.ShowFloatingButtonForDebug();
        SetStatus("已显示浮窗");
    }

    private void HideFloating_OnClick(object? sender, RoutedEventArgs e)
    {
        CurrentApp?.HideFloatingButtonForDebug();
        SetStatus("已隐藏浮窗");
    }

    private void ShowPreviewWindow(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _previewWindows.Add(window);
        window.Closed += (_, _) => _previewWindows.Remove(window);
        window.Show();
    }

    private void ManualGc_OnClick(object? sender, RoutedEventArgs e)
    {
        var before = GC.GetTotalMemory(false);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        var after = GC.GetTotalMemory(false);

        _logger.Information("Debug：手动 GC 完成，托管内存 {Before} -> {After} 字节", before, after);
        StatusTextBlock.Text =
            $"[{DateTime.Now:HH:mm:ss}] 手动 GC 完成：{before / 1024d / 1024d:F1} MB -> {after / 1024d / 1024d:F1} MB";
    }

    private void CrashUiThread_OnClick(object? sender, RoutedEventArgs e)
    {
        _logger.Warning("Debug：模拟 UI 线程未处理异常");
        RefreshCrashModeText();
        throw new InvalidOperationException("模拟崩溃：UI 线程未处理异常");
    }

    private void CrashBackgroundThread_OnClick(object? sender, RoutedEventArgs e)
    {
        _logger.Warning("Debug：模拟后台线程未处理异常");
        RefreshCrashModeText();
        var app = CurrentApp;
        var thread = new Thread(() =>
        {
            try
            {
                throw new InvalidOperationException("模拟崩溃：后台线程未处理异常");
            }
            catch (Exception ex)
            {
                // 真正未处理的后台线程异常会直接终止进程，来不及展示异常窗口；
                // 这里把异常转交全局异常处理器，以便按 Debug 行为打开异常处理窗口。
                app?.HandleExceptionWithTeachingSecurity(ex);
            }
        })
        {
            IsBackground = true,
            Name = "DebugCrashThread"
        };
        thread.Start();
    }

    private void CrashUnobservedTask_OnClick(object? sender, RoutedEventArgs e)
    {
        _logger.Warning("Debug：模拟未观察的任务异常");
        RefreshCrashModeText();
        CreateCompletedFaultedTask();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// 创建一个已完成但异常从未被等待或读取的任务，返回后用 GC 触发
    /// <see cref="TaskScheduler.UnobservedTaskException"/>。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateCompletedFaultedTask()
    {
        using var completed = new ManualResetEventSlim();
        _ = Task.Run(() =>
        {
            try
            {
                throw new InvalidOperationException("模拟崩溃：未观察的任务异常");
            }
            finally
            {
                completed.Set();
            }
        });
        completed.Wait();
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Abstractions;
using ImmersingHomework.Models;
using ImmersingHomework.Shared.Models;
using Serilog;

namespace ImmersingHomework.Controls;

public partial class HomeworkEditView : UserControl
{
    private readonly ILogger _logger = Log.ForContext<HomeworkEditView>();
    private IClassIslandService? _classIslandService;
    private IHomeworkStorageService? _storageService;
    private HomeworkItem? _editingItem;
    private DateOnly _date;

    /// <summary>
    /// 保存成功后触发，参数为保存后的完整作业、当前作业项以及是否为新增。
    /// 传递完整作业可让主界面直接复用内存中的结果，避免保存后再次读盘。
    /// </summary>
    public event Action<Homework, HomeworkItem, bool>? Saved;

    /// <summary>
    /// 删除成功后触发，参数为删除后的完整作业与被删除的作业项。
    /// 传递完整作业可让主界面直接播放删除动画，避免删除后重新读取磁盘。
    /// </summary>
    public event Action<Homework, HomeworkItem>? Deleted;

    public HomeworkEditView()
    {
        InitializeComponent();

        AppSettings.Instance.Tags.CollectionChanged += (_, _) => UpdateTagEmptyState();
        ContentInput.PropertyChanged += (_, e) =>
        {
            if (e.Property == HomeworkContentInput.TextProperty)
                UpdateContentCounter();
        };

        UpdateTagEmptyState();
        UpdateContentCounter();
    }

    private IHomeworkStorageService StorageService =>
        _storageService ?? throw new InvalidOperationException("HomeworkEditView 尚未初始化。");

    /// <summary>
    /// 注入依赖服务。本控件在 MainWindow.axaml 中以 XAML 方式创建，无法通过构造函数注入。
    /// </summary>
    public void Initialize(IClassIslandService classIslandService, IHomeworkStorageService storageService)
    {
        _classIslandService = classIslandService;
        _storageService = storageService;
        BuildSubjectWheel();
    }

    /// <summary>
    /// 载入要编辑的作业；<paramref name="item"/> 为 <see langword="null"/> 时表示新增作业。
    /// </summary>
    public void LoadHomework(HomeworkItem? item, DateOnly date)
    {
        _editingItem = item;
        _date = date;

        HideValidation();
        DeleteButton.IsVisible = item is not null;
        BuildSubjectWheel();

        if (item is null)
        {
            ContentInput.SetHomeworkContent(string.Empty, null, null);
            TagPicker.ClearSelection();
            UpdateTagEmptyState();
            UpdateContentCounter();
            return;
        }

        SelectSubject(item.Subject);
        ContentInput.SetHomeworkContent(item.Content, item.TemplateName, item.TemplateParameters);
        TagPicker.SetSelectedTags(item.Tags ?? []);
        UpdateTagEmptyState();
        UpdateContentCounter();
    }

    private void BuildSubjectWheel()
    {
        var useClassIslandSubjects = AppSettings.Instance.EnableClassIslandIPCService.Value
                                     && AppSettings.Instance.ClassIslandTakeoverSubjects.Value;

        List<string> subjects;
        if (useClassIslandSubjects && _classIslandService is not null)
        {
            try
            {
                subjects = _classIslandService.GetSubjects();
                if (subjects.Count == 0)
                    subjects = AppSettings.Instance.Subjects.ToList();
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "获取 ClassIsland 科目失败，改用本地科目列表");
                subjects = AppSettings.Instance.Subjects.ToList();
            }
        }
        else
        {
            subjects = AppSettings.Instance.Subjects.ToList();
        }

        var wheelSubjects = new List<string>();
        var seenSubjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSubject(string? subject)
        {
            var subjectName = subject?.Trim();
            if (string.IsNullOrEmpty(subjectName) || !seenSubjects.Add(subjectName))
                return;

            wheelSubjects.Add(subjectName);
        }

        // 设置中的顺序优先；当前选择和正在编辑的科目若已不在列表中，则补到末尾，
        // 避免编辑旧作业时因为科目被删除而丢失原科目。
        foreach (var subject in subjects)
            AddSubject(subject);

        AddSubject(GetSelectedSubject());
        AddSubject(_editingItem?.Subject);

        SubjectWheel.ItemsSource = wheelSubjects;
    }

    /// <summary>
    /// 抽屉退出时调用。科目和内容都存在且模板参数已填满时自动保存；
    /// 任一条件不满足则放弃本次更改，允许直接关闭抽屉。
    /// 返回 <see langword="false"/> 仅表示保存过程失败，此时应保持抽屉打开。
    /// </summary>
    public bool TrySaveIfReady()
    {
        HideValidation();

        var subject = GetSelectedSubject()?.Trim();
        var content = ContentInput.GetContent().Trim();
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(content))
            return true;

        if (ContentInput.HasUnfilledTemplateParameters())
        {
            _logger.Information("作业模板参数未填写完整，放弃自动保存");
            return true;
        }

        var isNew = _editingItem is null;
        var item = CreateHomeworkItem(subject, content);

        try
        {
            var homework = StorageService.Load(_date) ?? new Homework(_date, []);
            // 修改现有作业时原位替换，保持它在 HomeworkItems 中的位置不变；
            // 原作业项已不存在（例如文件被外部修改）时退化为追加。
            // 新增作业时按设置中的科目顺序插入，避免新科目总是落在末尾。
            if (isNew || !homework.ReplaceHomeworkItem(item))
                homework.AddHomeworkItem(item, AppSettings.Instance.Subjects);

            // 保存前把同一科目的作业项聚到一起，但保持科目当前的先后顺序，
            // 这样用户在拖拽模式中调整的科目位置不会被编辑操作打乱。
            homework.OrganizeHomeworkItems();
            StorageService.Save(homework);

            _editingItem = item;
            _logger.Information("作业已自动保存，ID: {Id}, 新增: {IsNew}", item.Id, isNew);
            Saved?.Invoke(homework, item, isNew);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "自动保存作业失败");
            ShowValidation("保存失败，请查看日志。");
            return false;
        }
    }

    private HomeworkItem CreateHomeworkItem(string subject, string content)
    {
        var tags = TagPicker.GetSelectedTags();
        var templateName = ContentInput.GetTemplateName();
        var templateParameters = ContentInput.GetTemplateParameters();

        if (_editingItem is null)
        {
            return new HomeworkItem(subject, content, tags)
            {
                TemplateName = templateName,
                TemplateParameters = templateParameters
            };
        }

        // HomeworkItem.Id 是 init-only，编辑时需要重新构造对象并保留原 ID。
        return new HomeworkItem(subject, content, tags)
        {
            Id = _editingItem.Id,
            TemplateName = templateName,
            TemplateParameters = templateParameters
        };
    }

    private void DeleteButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_editingItem is null)
            return;

        _ = DeleteHomeworkAsync(_editingItem);
    }

    private async Task DeleteHomeworkAsync(HomeworkItem item)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window is null)
            return;

        var dialog = new FAContentDialog
        {
            Title = "删除作业",
            Content = $"确定要删除 {item.Subject} 的这条作业吗？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消"
        };

        if (await dialog.ShowAsync(window) != FAContentDialogResult.Primary)
            return;

        try
        {
            var homework = StorageService.Load(_date);
            if (homework is not null)
            {
                homework.RemoveHomeworkItem(item);
                // 删除后同样整理，保持用户拖拽出的科目与作业顺序不变。
                homework.OrganizeHomeworkItems();
                StorageService.Save(homework);
            }
            else
            {
                // 文件已被外部删除时仍通知主界面刷新，但不额外创建空作业文件。
                homework = new Homework(_date, []);
            }

            _editingItem = null;
            _logger.Information("作业已删除，ID: {Id}", item.Id);
            Deleted?.Invoke(homework, item);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "删除作业失败");
            ShowValidation("删除失败，请查看日志。");
        }
    }

    private void SubjectWheel_OnSelectedSubjectChanged(string? subject) =>
        HideValidation();

    private string? GetSelectedSubject() => SubjectWheel.SelectedSubject;

    private void SelectSubject(string? subject)
    {
        if (!string.IsNullOrWhiteSpace(subject))
            SubjectWheel.SelectSubject(subject);
    }

    private void UpdateTagEmptyState() =>
        NoTagsText.IsVisible = AppSettings.Instance.Tags.Count == 0;

    private void UpdateContentCounter()
    {
        ContentCountText.Text = $"{ContentInput.GetContent().Length} 字";
    }

    private void ShowValidation(string message)
    {
        ValidationBar.Message = message;
        ValidationBar.IsOpen = true;
    }

    private void HideValidation()
    {
        ValidationBar.Message = string.Empty;
        ValidationBar.IsOpen = false;
    }
}

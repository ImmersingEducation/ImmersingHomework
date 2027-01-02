using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using ImmersingHomework.Enums;
using ImmersingHomework.Helper;
using ImmersingHomework.Shared.Models;
using Serilog;

namespace ImmersingHomework.Models;

public enum TeachingSecurityMode
{
    AutoExit, AutoRestart, ShowNotification
}

public enum HitokotoDisplayMode
{
    Hide, Content, ContentAndAuthor
}

public enum HitokotoSource
{
    HitokotoCn
}

/// <summary>
/// 全局唯一的应用设置。首次访问 <see cref="Instance"/> 时自行从磁盘读取 <c>Data/Settings.json</c>，
/// 之后任何属性或集合的变更都会经过 300ms 防抖自动写回磁盘，
/// 初始化与自动保存均不依赖服务层，也无需 DI 容器参与。
/// </summary>
public class AppSettings
{
    /// <summary>连续变更后延迟多久自动落盘，期间的再次变更会重新计时。</summary>
    private static readonly TimeSpan AutoSaveDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>放学后显示主界面等待时间的合法范围（秒）。</summary>
    public const int MinAfterSchoolWaitSeconds = 1;

    /// <summary>放学后显示主界面等待时间的合法范围（秒）。</summary>
    public const int MaxAfterSchoolWaitSeconds = 86400;

    /// <summary>放学后显示主界面等待时间的默认值（秒）。</summary>
    public const int DefaultAfterSchoolWaitSeconds = 120;

    private static readonly Lazy<AppSettings> LazyInstance =
        new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly JsonSerializerOptions LoadOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true };

    /// <summary>全局唯一的应用设置实例，无需再逐层传递，也不存在“尚未初始化”的中间状态。</summary>
    public static AppSettings Instance => LazyInstance.Value;

    private static ILogger Logger => Log.ForContext<AppSettings>();

    private static string DataDirectory => Path.Combine(Directory.GetCurrentDirectory(), "Data");

    private static string FilePath => Path.Combine(DataDirectory, "Settings.json");

    /// <summary>主界面背景图片的固定存放位置，用户选择的图片会被转换并复制到这里。</summary>
    public static string BackgroundImagePath => Path.Combine(DataDirectory, "Background.png");

    /// <summary>写盘可能由 UI 线程与自动保存的计时器并发触发，用它把序列化与写文件串行化。</summary>
    private readonly object _fileLock = new();

    private Timer? _autoSaveTimer;

    public ObservableCollection<string> Subjects { get; set; } = [
        "语文", "数学", "英语", "物理", "化学", "生物", "政治", "历史", "地理", "体育"
    ];
    public ObservableCollection<TagModel> Tags { get; set; } = [];

    public ObservableCollection<string> HomeworkTemplates { get; set; } = [];

    /// <summary>作业内容输入框中展示的快捷短语，点击后会插入到当前光标位置。</summary>
    public List<string> HomeworkQuickPhrase { get; set; } = ["P", "T", "订正", "背诵", "默写", "背默", "抄写"];

    /// <summary>快捷短语发生变化时触发，用于通知已经打开的输入控件刷新列表。</summary>
    public event EventHandler? HomeworkQuickPhraseChanged;
    
    public bool FirstLaunch { get; set; } = true;
    
    public ObservableProperty<bool> LaunchAtStartup { get; set; } = new(false);

    public ObservableProperty<bool> UrlSchemaRegistered { get; set; } = new(false);

    public ObservableProperty<ThemeMode> ThemeMode { get; set; } = new(Enums.ThemeMode.System);

    /// <summary>
    /// 自定义主题色，取值形如 <c>#FF0078D4</c>。为 <c>null</c> 时跟随系统强调色。
    /// 存成字符串而不是 <see cref="Avalonia.Media.Color"/>，是为了让 JSON 里能直接读懂、手改。
    /// </summary>
    public ObservableProperty<string?> ThemeAccentColor { get; set; } = new(null);

    public ObservableProperty<TeachingSecurityMode> TeachingSecurityMode { get; set; } =
        new(Models.TeachingSecurityMode.AutoRestart);

    /// <summary>
    /// 反弹窗拦截档位。该设置只在启动时读取，切换后需要重启软件才会生效。
    /// </summary>
    public ObservableProperty<AntiPopupLevel> AntiPopupLevel { get; set; } = new(Enums.AntiPopupLevel.Off);

    /// <summary>
    /// 上一次由“强力”档复制出来的随机文件名副本，用于下次启动时清理。
    /// 仅作内部记录，设置界面不展示。
    /// </summary>
    public ObservableProperty<string?> LastAntiPopupGhostExePath { get; set; } = new(null);

    /// <summary>
    /// 创建随机文件名副本时使用的原始可执行文件路径。从副本内部重启时改用它，
    /// 避免一直以副本身份运行、切回低档位后进程名仍然随机。
    /// </summary>
    public ObservableProperty<string?> AntiPopupGhostSourceExePath { get; set; } = new(null);

    public ObservableProperty<MainViewMode> MainViewMode { get; set; } = new(Enums.MainViewMode.FullScreen);

    /// <summary>当前平台是否支持桌面驻留模式（仅 Windows）。</summary>
    public static bool IsDesktopResidentSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// 桌面驻留模式下主界面窗口左上角的屏幕横坐标（物理像素）。
    /// 为 <see langword="null"/> 时表示尚未保存过位置，启动时居中显示。
    /// </summary>
    public ObservableProperty<int?> MainWindowX { get; set; } = new(null);

    /// <summary>
    /// 桌面驻留模式下主界面窗口左上角的屏幕纵坐标（物理像素）。
    /// 为 <see langword="null"/> 时表示尚未保存过位置，启动时居中显示。
    /// </summary>
    public ObservableProperty<int?> MainWindowY { get; set; } = new(null);

    /// <summary>桌面驻留模式下主界面窗口的宽度（DIP）。</summary>
    public ObservableProperty<double> MainWindowWidth { get; set; } = new(960);

    /// <summary>桌面驻留模式下主界面窗口的高度（DIP）。</summary>
    public ObservableProperty<double> MainWindowHeight { get; set; } = new(640);

    public ObservableProperty<int> MainViewColumns { get; set; } = new(4);

    public ObservableProperty<string> MainViewTitleText { get; set; } = new("作业");

    /// <summary>主界面自动滚动的速度，单位为像素/秒。</summary>
    public ObservableProperty<int> MainViewAutoScrollSpeed { get; set; } = new(50);

    /// <summary>是否为主界面启用淡色背景；关闭时使用默认背景色。</summary>
    public ObservableProperty<bool> EnableMainViewTintedBackground { get; set; } = new(false);

    /// <summary>是否为主界面启用高级材质效果。</summary>
    public ObservableProperty<bool> EnableMainViewAdvancedMaterial { get; set; } = new(false);

    public ObservableProperty<bool> HasMainViewBackgroundImage { get; set; } = new(false);

    /// <summary>主界面背景图片的透明度，取值范围 0~1。</summary>
    public ObservableProperty<double> MainViewBackgroundImageOpacity { get; set; } = new(0.2);

    /// <summary>主界面背景图片的模糊半径，单位为像素。</summary>
    public ObservableProperty<double> MainViewBackgroundImageBlur { get; set; } = new(0);

    public ObservableProperty<HitokotoDisplayMode> HitokotoDisplayMode { get; set; } =
        new(Models.HitokotoDisplayMode.Content);

    public ObservableProperty<HitokotoSource> HitokotoSource { get; set; } = new(Models.HitokotoSource.HitokotoCn);
    
    public ObservableProperty<int> HitokotoRefreshTimeSpan { get; set; } = new(120);
    
    public ObservableProperty<bool> EnableClassIslandIPCService { get; set; } = new(false);

    public ObservableProperty<bool> ClassIslandTakeoverSubjects { get; set; } = new(false);

    public ObservableProperty<bool> RemindHomeworkAssignmentAfterClass { get; set; } = new(false);

    public ObservableCollection<string> RemindEnableSubjects { get; set; } = [];
    
    public ObservableProperty<bool> RemindWhenDoublePeriod { get; set; } = new(false);
    
    public ObservableProperty<bool> ShowHomeworkAfterSchool { get; set; } = new(false);

    public ObservableProperty<int> AfterSchoolShowMainWindowWaitSecond { get; set; } = new(120);
    
    public ObservableProperty<bool> ShowHomeworkBeforeFirstClassNextDay { get; set; } = new(false);

    public ObservableProperty<UpdateChannel> UpdateChannel { get; set; } = new(Enums.UpdateChannel.Stable);

    public ObservableProperty<UpdateCheckBehavior> UpdateCheckBehavior { get; set; } =
        new(Enums.UpdateCheckBehavior.NoticeImmediately);
    
    /// <summary>浮窗靠屏幕左侧还是右侧显示。</summary>
    public ObservableProperty<FloatingWindowSide> FloatingWindowLeftOrRight { get; set; } =
        new(FloatingWindowSide.Left);

    /// <summary>浮窗的纵向位置，单位为物理像素。</summary>
    public ObservableProperty<int> FloatingButtonPositionY { get; set; } = new(100);

    /// <summary>
    /// 仅供 JSON 反序列化创建“磁盘副本”使用。副本不开启自动保存，
    /// 其存在的意义只是把文件里的取值搬到 <see cref="Instance"/> 上。
    /// 业务代码请直接使用 <see cref="Instance"/>，不要自行 new。
    /// </summary>
    public AppSettings()
    {
    }

    /// <summary>创建唯一实例：从磁盘加载取值，并开启防抖自动保存。</summary>
    private static AppSettings Load()
    {
        var settings = new AppSettings();
        settings.LoadFromDisk();
        settings.EnableAutoSave();
        Logger.Information("应用设置加载完成");
        return settings;
    }

    /// <summary>从 <c>Data/Settings.json</c> 读取取值；文件不存在或内容损坏时保留默认值。</summary>
    private void LoadFromDisk()
    {
        if (!File.Exists(FilePath))
        {
            Logger.Information("设置文件不存在，使用默认设置: {FilePath}", FilePath);
            return;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), LoadOptions);
            if (loaded is null)
            {
                Logger.Warning("设置文件内容无效，使用默认设置: {FilePath}", FilePath);
                return;
            }

            CopyFrom(loaded);
            Logger.Information("应用设置已加载: {FilePath}", FilePath);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "加载应用设置失败，使用默认设置: {FilePath}", FilePath);
        }
    }

    /// <summary>
    /// 把磁盘副本的取值搬到当前实例。集合原地替换（界面已绑定原实例），
    /// 属性只拷贝 <see cref="ObservableProperty{T}.Value"/>，同样是为了不换掉已绑定的包装对象。
    /// </summary>
    private void CopyFrom(AppSettings loaded)
    {
        Replace(Subjects, loaded.Subjects);
        Replace(Tags, loaded.Tags);
        Replace(HomeworkTemplates, loaded.HomeworkTemplates);
        HomeworkQuickPhrase = loaded.HomeworkQuickPhrase is null ? [] : [.. loaded.HomeworkQuickPhrase];
        Replace(RemindEnableSubjects, SubjectNameHelper.NormalizeNames(loaded.RemindEnableSubjects));

        FirstLaunch = loaded.FirstLaunch;
        LaunchAtStartup.Value = loaded.LaunchAtStartup.Value;
        UrlSchemaRegistered.Value = loaded.UrlSchemaRegistered.Value;
        ThemeMode.Value = loaded.ThemeMode.Value;
        ThemeAccentColor.Value = loaded.ThemeAccentColor.Value;
        TeachingSecurityMode.Value = loaded.TeachingSecurityMode.Value;

        var antiPopupLevel = loaded.AntiPopupLevel.Value;
        if (!Enum.IsDefined(antiPopupLevel))
            antiPopupLevel = Enums.AntiPopupLevel.Off;
        AntiPopupLevel.Value = antiPopupLevel;

        LastAntiPopupGhostExePath.Value = loaded.LastAntiPopupGhostExePath.Value;
        AntiPopupGhostSourceExePath.Value = loaded.AntiPopupGhostSourceExePath.Value;

        // 桌面驻留模式只支持 Windows，非 Windows 上即使配置文件里写着该模式也回退到全屏。
        var mainViewMode = loaded.MainViewMode.Value;
        if (!Enum.IsDefined(mainViewMode) ||
            (mainViewMode == Enums.MainViewMode.DesktopResident && !OperatingSystem.IsWindows()))
            mainViewMode = Enums.MainViewMode.FullScreen;

        MainViewMode.Value = mainViewMode;
        MainWindowX.Value = loaded.MainWindowX.Value;
        MainWindowY.Value = loaded.MainWindowY.Value;
        MainWindowWidth.Value = Math.Clamp(loaded.MainWindowWidth.Value, 640, 10000);
        MainWindowHeight.Value = Math.Clamp(loaded.MainWindowHeight.Value, 400, 10000);
        MainViewColumns.Value = Math.Clamp(loaded.MainViewColumns.Value, 1, 6);
        MainViewTitleText = loaded.MainViewTitleText;
        MainViewAutoScrollSpeed.Value = Math.Clamp(loaded.MainViewAutoScrollSpeed.Value, 10, 300);
        EnableMainViewTintedBackground.Value = loaded.EnableMainViewTintedBackground.Value;
        EnableMainViewAdvancedMaterial.Value = loaded.EnableMainViewAdvancedMaterial.Value;
        HasMainViewBackgroundImage.Value = loaded.HasMainViewBackgroundImage.Value;
        MainViewBackgroundImageOpacity.Value = Math.Clamp(loaded.MainViewBackgroundImageOpacity.Value, 0, 1);
        MainViewBackgroundImageBlur.Value = Math.Clamp(loaded.MainViewBackgroundImageBlur.Value, 0, 30);
        EnableClassIslandIPCService.Value = loaded.EnableClassIslandIPCService.Value;
        ClassIslandTakeoverSubjects.Value = loaded.ClassIslandTakeoverSubjects.Value;
        RemindHomeworkAssignmentAfterClass.Value = loaded.RemindHomeworkAssignmentAfterClass.Value;
        RemindWhenDoublePeriod.Value = loaded.RemindWhenDoublePeriod.Value;
        ShowHomeworkAfterSchool.Value = loaded.ShowHomeworkAfterSchool.Value;
        var afterSchoolWaitSeconds = loaded.AfterSchoolShowMainWindowWaitSecond.Value;
        if (afterSchoolWaitSeconds < MinAfterSchoolWaitSeconds || afterSchoolWaitSeconds > MaxAfterSchoolWaitSeconds)
            afterSchoolWaitSeconds = DefaultAfterSchoolWaitSeconds;
        AfterSchoolShowMainWindowWaitSecond.Value = afterSchoolWaitSeconds;
        ShowHomeworkBeforeFirstClassNextDay.Value = loaded.ShowHomeworkBeforeFirstClassNextDay.Value;
        HitokotoDisplayMode.Value = loaded.HitokotoDisplayMode.Value;
        HitokotoSource.Value = loaded.HitokotoSource.Value;
        HitokotoRefreshTimeSpan.Value = loaded.HitokotoRefreshTimeSpan.Value;
        UpdateChannel.Value = loaded.UpdateChannel.Value;
        UpdateCheckBehavior.Value = loaded.UpdateCheckBehavior.Value;
        FloatingWindowLeftOrRight.Value = loaded.FloatingWindowLeftOrRight.Value;
        FloatingButtonPositionY.Value = loaded.FloatingButtonPositionY.Value;
    }

    /// <summary>快捷短语列表被修改后调用：刷新已打开的输入控件并计划自动保存。</summary>
    public void NotifyHomeworkQuickPhraseChanged()
    {
        ScheduleAutoSave();
        HomeworkQuickPhraseChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source)
        {
            target.Add(item);
        }
    }

    /// <summary>监听全部设置项，变更时重置防抖计时器；加载阶段尚未订阅，因此读盘不会触发写盘。</summary>
    private void EnableAutoSave()
    {
        Watch(Subjects, ScheduleAutoSave);
        Watch(Tags, ScheduleAutoSave);
        Watch(HomeworkTemplates, ScheduleAutoSave);
        Watch(RemindEnableSubjects, ScheduleAutoSave);

        Watch(LaunchAtStartup, ScheduleAutoSave);
        Watch(UrlSchemaRegistered, ScheduleAutoSave);
        Watch(ThemeMode, ScheduleAutoSave);
        Watch(ThemeAccentColor, ScheduleAutoSave);
        Watch(TeachingSecurityMode, ScheduleAutoSave);
        Watch(AntiPopupLevel, ScheduleAutoSave);
        Watch(LastAntiPopupGhostExePath, ScheduleAutoSave);
        Watch(AntiPopupGhostSourceExePath, ScheduleAutoSave);
        Watch(MainViewMode, ScheduleAutoSave);
        Watch(MainWindowX, ScheduleAutoSave);
        Watch(MainWindowY, ScheduleAutoSave);
        Watch(MainWindowWidth, ScheduleAutoSave);
        Watch(MainWindowHeight, ScheduleAutoSave);
        Watch(MainViewColumns, ScheduleAutoSave);
        Watch(MainViewTitleText, ScheduleAutoSave);
        Watch(MainViewAutoScrollSpeed, ScheduleAutoSave);
        Watch(EnableMainViewTintedBackground, ScheduleAutoSave);
        Watch(EnableMainViewAdvancedMaterial, ScheduleAutoSave);
        Watch(HasMainViewBackgroundImage, ScheduleAutoSave);
        Watch(MainViewBackgroundImageOpacity, ScheduleAutoSave);
        Watch(MainViewBackgroundImageBlur, ScheduleAutoSave);
        Watch(EnableClassIslandIPCService, ScheduleAutoSave);
        Watch(ClassIslandTakeoverSubjects, ScheduleAutoSave);
        Watch(RemindHomeworkAssignmentAfterClass, ScheduleAutoSave);
        Watch(RemindWhenDoublePeriod, ScheduleAutoSave);
        Watch(ShowHomeworkAfterSchool, ScheduleAutoSave);
        Watch(AfterSchoolShowMainWindowWaitSecond, ScheduleAutoSave);
        Watch(ShowHomeworkBeforeFirstClassNextDay, ScheduleAutoSave);
        Watch(HitokotoDisplayMode, ScheduleAutoSave);
        Watch(HitokotoSource, ScheduleAutoSave);
        Watch(HitokotoRefreshTimeSpan, ScheduleAutoSave);
        Watch(UpdateChannel, ScheduleAutoSave);
        Watch(UpdateCheckBehavior, ScheduleAutoSave);
        Watch(FloatingWindowLeftOrRight, ScheduleAutoSave);
        Watch(FloatingButtonPositionY, ScheduleAutoSave);

        _autoSaveTimer = new Timer(_ => Save(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private static void Watch<T>(ObservableCollection<T> collection, Action onChanged)
    {
        collection.CollectionChanged += (_, _) => onChanged();
    }

    private static void Watch<T>(ObservableProperty<T> property, Action onChanged)
    {
        property.ValueChanged += _ => onChanged();
    }

    /// <summary>把已挂起的自动保存重新推迟 300ms，连续操作只会落盘一次。</summary>
    private void ScheduleAutoSave()
    {
        _autoSaveTimer?.Change(AutoSaveDelay, Timeout.InfiniteTimeSpan);
        Logger.Debug("应用设置已变更，{Delay} 后自动保存", AutoSaveDelay);
    }

    /// <summary>立即把当前设置写入磁盘，并取消已挂起的自动保存。</summary>
    public void Save()
    {
        _autoSaveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        lock (_fileLock)
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SaveOptions));
                Logger.Debug("应用设置已保存: {FilePath}", FilePath);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "保存应用设置失败");
            }
        }
    }
}
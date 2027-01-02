using System;
using System.Timers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Abstractions;
using ImmersingHomework.Controls;
using ImmersingHomework.Helper;
using ImmersingHomework.Models;
using Serilog;
using Timer = System.Timers.Timer;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
    private readonly ILogger _logger = Log.ForContext<MainWindow>();
    private Timer _hitokotoTimer;

    private bool _isAutoScrollEnabled;
    private bool _isSyncingCalendarDate;
    private string? _lastHitokotoText;

    private event Action<DateOnly> DateChanged;
    
    public event EventHandler? WindowMinimized;
    public event EventHandler? WindowActivated;
    public event EventHandler? WindowDeactivated;

    public DateOnly Date
    {
        get;
        set
        {
            field = value;
            DateChanged?.Invoke(field);
        }
    }

    private readonly IHomeworkStorageService _storageService;
    private readonly ISnapshotStorageService _snapshotStorageService;
    private readonly IHomeworkMergeService _homeworkMergeService;
    private readonly IHitokotoService _hitokotoService;
    private readonly IClassIslandService _classIslandService;

    public MainWindow(
        IHomeworkStorageService storageService,
        ISnapshotStorageService snapshotStorageService,
        IHomeworkMergeService homeworkMergeService,
        IHitokotoService hitokotoService,
        IClassIslandService classIslandService)
    {
        _logger.Information("MainWindow 初始化开始");
        InitializeComponent();

        InitializeMainViewThemeColors();

        UpdateTitleText(AppSettings.Instance.MainViewTitleText.Value);
        AppSettings.Instance.MainViewTitleText.ValueChanged += UpdateTitleText;

        AdvancedMaterialSurface.MaterialStateChanged += OnAdvancedMaterialSurfaceStateChanged;
        AppSettings.Instance.EnableMainViewAdvancedMaterial.ValueChanged += OnAdvancedMaterialSettingChanged;
        this.LayoutUpdated += OnLayoutUpdated;

        ApplyBackgroundImage();
        ApplyAdvancedMaterialState();
        AppSettings.Instance.HasMainViewBackgroundImage.ValueChanged += OnBackgroundImageSettingChanged;
        AppSettings.Instance.MainViewBackgroundImageOpacity.ValueChanged += OnBackgroundImageOpacityChanged;
        AppSettings.Instance.MainViewBackgroundImageBlur.ValueChanged += OnBackgroundImageBlurChanged;

        // 时光机面板通过 RenderTransform 滑动，避免动画 Canvas.Bottom/Height 触发布局。
        TimeMachinePanel.RenderTransform = _timeMachinePanelTransform;
        _previewDebounceTimer = new DispatcherTimer { Interval = PreviewSelectionDebounce };
        _previewDebounceTimer.Tick += PreviewDebounceTimer_OnTick;

        _storageService = storageService;
        _snapshotStorageService = snapshotStorageService;
        _homeworkMergeService = homeworkMergeService;
        _hitokotoService = hitokotoService;
        _classIslandService = classIslandService;

        // HomeworkPanel / HomeworkEditView 由 MainWindow.axaml 以 XAML 方式创建，
        // 无法使用构造函数注入，由这里显式注入
        HomeworkPanel.Initialize(storageService, classIslandService);
        // 主面板始终允许拖拽排序；冻结状态由 IsFrozen 单独阻止所有作业操作。
        // 时光机打开时由 SetTimeMachineState 临时关闭。
        HomeworkPanel.IsDragModeEnabled = true;

        // 滚动和层间位移都会改变卡片位置，高级材质据此刷新镂空区域。
        HomeworkPanel.ScrollOffsetChanged += OnHomeworkScrollOffsetChanged;
        HomeworkPanel.RenderTransform = _homeworkContentTransform;
        _homeworkContentTransform.PropertyChanged += OnHomeworkTransformPropertyChanged;

        MainDrawerEditView.Initialize(classIslandService, storageService);

        MainDrawerEditView.Saved += OnMainDrawerHomeworkSaved;
        MainDrawerEditView.Deleted += OnMainDrawerHomeworkDeleted;

        UpdateTimeMachineSelection(null);

        if (IsDesktopResidentMode)
            ConfigureDesktopResidentWindow();
        else
            WindowState = WindowState.FullScreen;
        
        DateChanged += UpdateDateText;
        DateChanged += UpdateGoBackTodayButtonVisibility;
        DateChanged += SyncCalendarDate;
        DateChanged += (date) => HomeworkPanel.Date = date;
        // 日期切换后旧快照列表已不再适用，直接收起时光机。
        // 日期变化时不播放退出动画，并让旧日期的动画结果失效。
        DateChanged += _ =>
        {
            _snapshotHomeworkCache.Clear();
            _homeworkContentVersion++;
            CloseTimeMachine(restoreContent: true, animateRestore: false);
        };
        Date = DateOnly.FromDateTime(DateTime.Now);
        
        CalendarPopup.PlacementTarget = DateButton;

        // 打开状态下按 Esc 直接关闭主抽屉
        KeyDown += MainWindow_OnKeyDown;

        // Button 会在自己的 PointerPressed/Released 中把事件标记为已处理，
        // 因此需要 handledEventsToo 才能可靠地驱动冻结长按进度
        FreezeButton.AddHandler(PointerPressedEvent, FreezeButton_OnPointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        FreezeButton.AddHandler(PointerReleasedEvent, FreezeButton_OnPointerReleased,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        FreezeButton.AddHandler(PointerCaptureLostEvent, FreezeButton_OnPointerCaptureLost,
            RoutingStrategies.Direct);
        
        this.Activated += (s, e) => 
        {
            _logger.Debug("窗口激活");
            // 窗口可能跨过零点后才重新激活，此时“今天”已经变化。
            UpdateDateText(Date);
            UpdateGoBackTodayButtonVisibility(Date);
            WindowActivated?.Invoke(this, EventArgs.Empty);
        };
        this.Deactivated += (s, e) => 
        {
            _logger.Debug("窗口失活");
            WindowDeactivated?.Invoke(this, EventArgs.Empty);
        };

        Closed += (_, _) =>
        {
            ActualThemeVariantChanged -= OnActualThemeVariantChanged;
            AppSettings.Instance.ThemeAccentColor.ValueChanged -= OnThemeAccentColorChanged;
            AppSettings.Instance.EnableMainViewTintedBackground.ValueChanged -= OnTintedBackgroundSettingChanged;
            AppSettings.Instance.MainViewTitleText.ValueChanged -= UpdateTitleText;
            AppSettings.Instance.EnableMainViewAdvancedMaterial.ValueChanged -= OnAdvancedMaterialSettingChanged;
            AppSettings.Instance.HasMainViewBackgroundImage.ValueChanged -= OnBackgroundImageSettingChanged;
            AppSettings.Instance.MainViewBackgroundImageOpacity.ValueChanged -= OnBackgroundImageOpacityChanged;
            AppSettings.Instance.MainViewBackgroundImageBlur.ValueChanged -= OnBackgroundImageBlurChanged;
            AdvancedMaterialSurface.MaterialStateChanged -= OnAdvancedMaterialSurfaceStateChanged;
            this.LayoutUpdated -= OnLayoutUpdated;
            PositionChanged -= MainWindow_OnDesktopResidentPositionChanged;
            SizeChanged -= MainWindow_OnDesktopResidentSizeChanged;
            WindowFrame.SizeChanged -= WindowFrame_OnDesktopResidentSizeChanged;
            HomeworkPanel.ScrollOffsetChanged -= OnHomeworkScrollOffsetChanged;
            _homeworkContentTransform.PropertyChanged -= OnHomeworkTransformPropertyChanged;
            ClearAdvancedMaterialClip();
            MainViewBackgroundImage.Source = null;
            MainViewMaterialBackgroundImage.Source = null;
            _backgroundImageBitmap?.Dispose();
            _backgroundImageBitmap = null;
        };

        HomeworkPanel.FrozenChanged += ApplyFrozenState;
        HomeworkPanel.EditRequested += item => OpenMainDrawer(item);
        HomeworkPanel.Refresh();
        _logger.Information("MainWindow 初始化完成");
    }

    /// <summary>
    /// 主界面底色与卡片底色跟随当前主题色生成，并在主题色、明暗模式变化时刷新。
    /// </summary>
    private void InitializeMainViewThemeColors()
    {
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        AppSettings.Instance.ThemeAccentColor.ValueChanged += OnThemeAccentColorChanged;
        AppSettings.Instance.EnableMainViewTintedBackground.ValueChanged += OnTintedBackgroundSettingChanged;
        UpdateMainViewThemeColors();
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) =>
        UpdateMainViewThemeColors();

    private void OnTintedBackgroundSettingChanged(bool _) =>
        UpdateMainViewThemeColors();

    private void OnThemeAccentColorChanged(string? _)
    {
        // App 收到同一事件后也会投递主题色应用；这里同样投递到 UI 线程队列，
        // 保证在 FluentAvaloniaTheme 更新强调色之后才读取新主题色生成底色。
        Dispatcher.UIThread.Post(UpdateMainViewThemeColors);
    }

    private void UpdateMainViewThemeColors()
    {
        if (!AppSettings.Instance.EnableMainViewTintedBackground.Value)
        {
            // 关闭淡色背景时移除窗口级覆盖，回退到应用主题的默认背景色。
            Resources.Remove("ApplicationPageBackgroundThemeBrush");
            Resources.Remove("CardBackgroundFillColorDefaultBrush");
            return;
        }

        var accent = ThemeAccentHelper.GetCurrentAccentColor() ?? Color.FromRgb(0x00, 0x78, 0xD4);

        Color pageColor;
        Color cardColor;
        if (ActualThemeVariant == ThemeVariant.Dark)
        {
            // 深色主题用带主题色的深灰蓝底替代近黑，卡片略亮于主背景。
            pageColor = MixColor(Color.FromRgb(0x1A, 0x1E, 0x26), accent, 0.16);
            cardColor = WithAlpha(MixColor(Color.FromRgb(0x2C, 0x32, 0x3E), accent, 0.16), 0xCC);
        }
        else
        {
            // 浅色主题在白色中混入少量主题色，得到柔和的淡色底替代纯白。
            pageColor = MixColor(Colors.White, accent, 0.10);
            cardColor = WithAlpha(MixColor(Colors.White, accent, 0.04), 0xCC);
        }

        Resources["ApplicationPageBackgroundThemeBrush"] = new SolidColorBrush(pageColor);
        Resources["CardBackgroundFillColorDefaultBrush"] = new SolidColorBrush(cardColor);
    }

    private static Color MixColor(Color from, Color to, double amount)
    {
        var t = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    private static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);

    public void UpdateTitleText(string? text)
    {
        PanelTitleTextBlock.Text = text ?? "";
    }
    
    public void UpdateDateText(DateOnly date)
    {
        // 顶部大标题在查看今天时追加“今天”，查看其它日期时保持原样。
        DateTextBlock.Text = $"{Date.Month}月{Date.Day}日"
            + (date == DateOnly.FromDateTime(DateTime.Now) ? " 今天" : string.Empty);
    }

    /// <summary>
    /// 只有当前查看的日期不是今天时，才显示“回到今天”按钮。
    /// </summary>
    private void UpdateGoBackTodayButtonVisibility(DateOnly date)
    {
        // 隐藏整个材质表面，内部按钮自然一起隐藏；只隐藏按钮的话，外层材质仍会绘制并镂空背景。
        GoBackTodaySurface.IsVisible = date != DateOnly.FromDateTime(DateTime.Now);
    }

    private void DateButton_OnClick(object? sender, RoutedEventArgs e)
    {
        CalendarPopup.IsOpen = true;
    }

    private void Calendar_OnSelectedDatesChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingCalendarDate)
            return;

        Date = Calendar.SelectedDate.HasValue
            ? DateOnly.FromDateTime(Calendar.SelectedDate.Value)
            : Date;
    }

    /// <summary>
    /// 让日历选择器的选中日期与显示月份跟随当前日期，避免外部修改 Date 后选择器停留在旧日期。
    /// </summary>
    private void SyncCalendarDate(DateOnly date)
    {
        if (_isSyncingCalendarDate)
            return;

        _isSyncingCalendarDate = true;
        try
        {
            var dateTime = date.ToDateTime(TimeOnly.MinValue);
            Calendar.SelectedDate = dateTime;
            Calendar.DisplayDate = dateTime;
        }
        finally
        {
            _isSyncingCalendarDate = false;
        }
    }

    private void MainWindow_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape)
            return;

        // 时光机层级高于主抽屉，优先关闭
        if (_timeMachineState == TimeMachineState.Opened)
        {
            CloseTimeMachine();
            e.Handled = true;
            return;
        }

        if (_mainDrawerState != MainDrawerState.Opened)
            return;

        CloseMainDrawer();
        e.Handled = true;
    }

    private void MinimizeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        WindowMinimized?.Invoke(this, EventArgs.Empty);
    }

    private void AutoScrollButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _isAutoScrollEnabled = !_isAutoScrollEnabled;

        HomeworkPanel.IsAutoScrollEnabled = _isAutoScrollEnabled;

        AutoScrollIcon.Symbol = _isAutoScrollEnabled ? FASymbol.Pause : FASymbol.ChevronDown;
        ToolTip.SetTip(AutoScrollButton, _isAutoScrollEnabled ? "停止自动滚动" : "自动滚动");
        _logger.Debug("自动滚动状态切换为: {Enabled}", _isAutoScrollEnabled);
    }

    private void GoBackTodayButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (Date == today)
            return;

        _logger.Information("回到今天: {Date}", today);
        Date = today;
    }
}

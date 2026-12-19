using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Abstractions;
using ImmersingHomework.Controls;
using ImmersingHomework.Enums;
using ImmersingHomework.Shared.Enums;
using ImmersingHomework.Models;
using ImmersingHomework.Shared.Models;
using ImmersingHomework.Shared.Services;
using ImmersingHomework.Services;
using Serilog;
using Timer = System.Timers.Timer;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
    private readonly ILogger _logger = Log.ForContext<MainWindow>();
    private Timer _hitokotoTimer;
    private bool _isFrozen;
    private bool _isAutoScrollEnabled;
    private string? _lastHitokotoText;

    /// <summary>桌面驻留模式窗口的圆角半径。</summary>
    private const double DesktopResidentCornerRadius = 16;

    private const double DesktopResidentMinWidth = 640;
    private const double DesktopResidentMinHeight = 400;
    private const double DesktopResidentMaxSize = 10000;

    /// <summary>是否处于“调整窗口”遮罩模式。</summary>
    private bool _isWindowAdjustmentMode;

    /// <summary>桌面驻留窗口的位置/尺寸是否已经按设置应用过。</summary>
    private bool _desktopResidentBoundsApplied;

    /// <summary>正在应用设置中的窗口位置/尺寸，避免回写事件覆盖用户刚保存的值。</summary>
    private bool _isApplyingDesktopResidentBounds;

    /// <summary>
    /// 桌面驻留模式是否在启动时启用并已固定下来。运行期间修改设置不会改变该窗口形态，
    /// 且非 Windows 平台不支持桌面驻留模式。
    /// </summary>
    private readonly bool _isDesktopResidentMode =
        AppSettings.IsDesktopResidentSupported &&
        AppSettings.Instance.MainViewMode.Value == MainViewMode.DesktopResident;

    private bool IsDesktopResidentMode => _isDesktopResidentMode;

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
    /// 连续滚动轮盘时，等待用户停下来后再加载并预览快照，避免每一帧都重建作业内容。
    /// </summary>
    private static readonly TimeSpan PreviewSelectionDebounce = TimeSpan.FromMilliseconds(80);

    private DispatcherTimer? _previewDebounceTimer;

    /// <summary>
    /// 正在进行的异步加载数量。多个加载重叠时，全部结束后才隐藏等待浮层。
    /// </summary>
    private int _homeworkLoadingCount;

    /// <summary>
    /// 轮盘松手后、预览加载真正开始前的等待状态。让进度环在松手时立即出现。
    /// </summary>
    private bool _previewSelectionLoading;

    /// <summary>
    /// 按文件路径缓存快照的异步加载任务。快照文件不会在生成后修改，
    /// 因此同一路径可以安全复用；替换/合并使用过的快照会从缓存移除。
    /// </summary>
    private readonly Dictionary<string, Task<Homework?>> _snapshotHomeworkCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 主作业面板的层间位移。高级材质开启时卡片移动会让镂空区域错位，
    /// 因此需要监听这个变换并实时刷新素材裁剪。
    /// </summary>
    private TranslateTransform _homeworkContentTransform = new();

    /// <summary>
    /// 当前主内容区正在预览的快照，以及它在时光机列表中的位置。
    /// </summary>
    private SnapshotInfo? _previewedSnapshot;
    private int _previewedSnapshotIndex = -1;

    /// <summary>
    /// 等待处理的预览目标。快速连续切换快照时只保留最新目标，避免动画互相覆盖。
    /// </summary>
    private SnapshotInfo? _pendingPreviewSnapshot;
    private bool _hasPendingPreviewSnapshot;
    private bool _isPreviewTransitionRunning;
    private CancellationTokenSource? _previewTransitionCts;

    /// <summary>
    /// 作业内容版本号。直接展示新内容会让正在进行的异步恢复失效，
    /// 防止旧结果结束后覆盖新内容。
    /// </summary>
    private int _homeworkContentVersion;

    /// <summary>
    /// 替换/合并正在改变主内容区时，暂时忽略关闭请求，避免动画结果覆盖恢复后的内容。
    /// </summary>
    private bool _isTimeMachineActionInProgress;

    /// <summary>
    /// 冻结状态下长按解冻所需的时间
    /// </summary>
    private static readonly TimeSpan FreezeHoldDuration = TimeSpan.FromMilliseconds(500);

    private readonly Stopwatch _freezeHoldStopwatch = new();
    private DispatcherTimer? _freezeHoldTimer;
    private bool _isFreezeHoldActive;
    private bool _suppressFreezeClick;
    private const string FrozenHintText = "作业已冻结，请解除冻结后编辑作业";
    private static readonly IBrush FrozenBrush = new SolidColorBrush(Avalonia.Media.Color.FromRgb(211, 211, 211));
    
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
    private Bitmap? _clipboardBitmap;
    private Bitmap? _backgroundImageBitmap;
    private readonly BlurEffect _backgroundImageBlurEffect = new();
    private readonly BlurEffect _materialBackgroundImageBlurEffect = new();

    /// <summary>
    /// 材质区域使用背景图片时至少应用的模糊半径，让背景图片更接近磨砂材质。
    /// </summary>
    private const double MaterialBackgroundImageMinBlur = 16;

    private bool _advancedMaterialClipUpdateQueued;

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

    public MainWindow(
        IHomeworkStorageService storageService,
        ISnapshotStorageService snapshotStorageService,
        IHomeworkMergeService homeworkMergeService,
        IHitokotoService hitokotoService,
        IClassIslandService classIslandService)
    {
        _logger.Information("MainWindow 初始化开始");
        InitializeComponent();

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

    #region 桌面驻留窗口

    /// <summary>
    /// 桌面驻留模式：无边框、16px 圆角、普通窗口（非全屏），
    /// 位置与尺寸取自 <see cref="AppSettings"/>，首次启动时居中显示。
    /// </summary>
    private void ConfigureDesktopResidentWindow()
    {
        _logger.Information("主界面以桌面驻留模式启动");

        WindowDecorations = WindowDecorations.None;
        WindowState = WindowState.Normal;
        WindowStartupLocation = WindowStartupLocation.Manual;
        CanResize = true;
        MinWidth = DesktopResidentMinWidth;
        MinHeight = DesktopResidentMinHeight;

        WindowFrame.CornerRadius = new CornerRadius(DesktopResidentCornerRadius);
        WindowFrame.ClipToBounds = true;
        WindowFrame.SizeChanged += WindowFrame_OnDesktopResidentSizeChanged;
        UpdateWindowFrameClip(WindowFrame.Bounds.Size);
        AdjustWindowSurface.IsVisible = true;

        Width = Math.Clamp(AppSettings.Instance.MainWindowWidth.Value,
            DesktopResidentMinWidth, DesktopResidentMaxSize);
        Height = Math.Clamp(AppSettings.Instance.MainWindowHeight.Value,
            DesktopResidentMinHeight, DesktopResidentMaxSize);

        // 在显示前先按设置确定位置；Opened 后再补一次，防止系统在首次显示时改回默认位置。
        ApplyDesktopResidentBoundsOnce();
        Opened += (_, _) => ApplyDesktopResidentBoundsOnce();
        PositionChanged += MainWindow_OnDesktopResidentPositionChanged;
        SizeChanged += MainWindow_OnDesktopResidentSizeChanged;

        RegisterWindowResizeHandles();
    }

    /// <summary>
    /// 遮罩里的八方向按钮使用指针按下事件启动系统级缩放，
    /// 不能用 Click：等到 Click 时拖动已经结束了。
    /// </summary>
    private void RegisterWindowResizeHandles()
    {
        RegisterWindowResizeHandle(ResizeLeftButton, WindowEdge.West);
        RegisterWindowResizeHandle(ResizeTopLeftButton, WindowEdge.NorthWest);
        RegisterWindowResizeHandle(ResizeTopButton, WindowEdge.North);
        RegisterWindowResizeHandle(ResizeTopRightButton, WindowEdge.NorthEast);
        RegisterWindowResizeHandle(ResizeRightButton, WindowEdge.East);
        RegisterWindowResizeHandle(ResizeBottomRightButton, WindowEdge.SouthEast);
        RegisterWindowResizeHandle(ResizeBottomButton, WindowEdge.South);
        RegisterWindowResizeHandle(ResizeBottomLeftButton, WindowEdge.SouthWest);
    }

    private void RegisterWindowResizeHandle(Button button, WindowEdge edge)
    {
        button.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!_isWindowAdjustmentMode || !IsDesktopResidentMode)
                return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;

            BeginResizeDrag(edge, e);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void ApplyDesktopResidentBoundsOnce()
    {
        if (_desktopResidentBoundsApplied)
            return;

        _desktopResidentBoundsApplied = true;
        ApplyDesktopResidentBounds();
    }

    private void WindowFrame_OnDesktopResidentSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateWindowFrameClip(e.NewSize);

    private void UpdateWindowFrameClip(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
            return;

        WindowFrame.Clip = new RectangleGeometry
        {
            Rect = new Rect(size),
            RadiusX = DesktopResidentCornerRadius,
            RadiusY = DesktopResidentCornerRadius
        };
    }

    /// <summary>
    /// 应用设置中的窗口位置与尺寸。没有保存过位置时以主屏幕工作区居中，
    /// 保存的位置已不在任何屏幕上时同样回退到居中，避免窗口“消失”在屏幕外。
    /// </summary>
    private void ApplyDesktopResidentBounds()
    {
        _isApplyingDesktopResidentBounds = true;
        try
        {
            var width = Math.Clamp(AppSettings.Instance.MainWindowWidth.Value,
                DesktopResidentMinWidth, DesktopResidentMaxSize);
            var height = Math.Clamp(AppSettings.Instance.MainWindowHeight.Value,
                DesktopResidentMinHeight, DesktopResidentMaxSize);
            Width = width;
            Height = height;

            Screen? screen = null;
            if (AppSettings.Instance.MainWindowX.Value is { } savedX &&
                AppSettings.Instance.MainWindowY.Value is { } savedY)
            {
                var savedPosition = new PixelPoint(savedX, savedY);
                screen = Screens.ScreenFromPoint(savedPosition);
                if (screen is not null)
                {
                    Position = savedPosition;
                    return;
                }
            }

            screen ??= Screens.Primary;
            if (screen is null)
                return;

            var scaling = screen.Scaling;
            var pixelWidth = (int)Math.Ceiling(width * scaling);
            var pixelHeight = (int)Math.Ceiling(height * scaling);
            var area = screen.WorkingArea;
            Position = new PixelPoint(
                area.X + Math.Max(0, (area.Width - pixelWidth) / 2),
                area.Y + Math.Max(0, (area.Height - pixelHeight) / 2));
        }
        finally
        {
            _isApplyingDesktopResidentBounds = false;
        }
    }

    private void MainWindow_OnDesktopResidentPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (!IsDesktopResidentMode || !_desktopResidentBoundsApplied || _isApplyingDesktopResidentBounds)
            return;

        AppSettings.Instance.MainWindowX.Value = e.Point.X;
        AppSettings.Instance.MainWindowY.Value = e.Point.Y;
    }

    private void MainWindow_OnDesktopResidentSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!IsDesktopResidentMode || !_desktopResidentBoundsApplied || _isApplyingDesktopResidentBounds)
            return;

        AppSettings.Instance.MainWindowWidth.Value =
            Math.Round(Math.Max(DesktopResidentMinWidth, e.NewSize.Width), 2);
        AppSettings.Instance.MainWindowHeight.Value =
            Math.Round(Math.Max(DesktopResidentMinHeight, e.NewSize.Height), 2);
    }

    /// <summary>把当前窗口位置与尺寸写回设置，锁定调整模式时调用。</summary>
    private void SaveDesktopResidentBounds()
    {
        if (!IsDesktopResidentMode)
            return;

        AppSettings.Instance.MainWindowX.Value = Position.X;
        AppSettings.Instance.MainWindowY.Value = Position.Y;

        var size = ClientSize;
        if (size.Width > 0)
            AppSettings.Instance.MainWindowWidth.Value = Math.Round(size.Width, 2);
        if (size.Height > 0)
            AppSettings.Instance.MainWindowHeight.Value = Math.Round(size.Height, 2);
    }

    private void AdjustWindowButton_OnClick(object? sender, RoutedEventArgs e) =>
        SetWindowAdjustmentMode(true);

    private void LockWindowButton_OnClick(object? sender, RoutedEventArgs e) =>
        SetWindowAdjustmentMode(false);

    private void SetWindowAdjustmentMode(bool enabled)
    {
        if (!IsDesktopResidentMode)
            return;

        _isWindowAdjustmentMode = enabled;
        WindowAdjustmentOverlay.IsVisible = enabled;
        WindowAdjustmentOverlay.IsHitTestVisible = enabled;

        if (enabled)
        {
            _logger.Information("进入窗口调整模式");
            return;
        }

        SaveDesktopResidentBounds();
        _logger.Information("退出窗口调整模式，已保存窗口位置与尺寸");
    }

    private void WindowAdjustmentMoveSurface_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_isWindowAdjustmentMode || !IsDesktopResidentMode)
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // 交给系统处理窗口拖动，松开后会通过 PositionChanged 自动写回设置。
        BeginMoveDrag(e);
        e.Handled = true;
    }

    #endregion


    public void UpdateTitleText(string? text)
    {
        PanelTitleTextBlock.Text = text ?? "";
    }
    
    public void UpdateDateText(DateOnly date)
    {
        DateText.Text = $"{ Date.Month }月{ Date.Day }日";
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

    /// <summary>
    /// 高级材质真正生效的条件：设置已开启，且原生材质后端已经附加成功。
    /// 后端不可用时保留正常窗口底色，避免主界面变成透明窗口。
    /// </summary>
    private bool IsAdvancedMaterialActive =>
        AppSettings.Instance.EnableMainViewAdvancedMaterial.Value && TopBarMaterial.IsNativeMaterialActive;

    private void OnAdvancedMaterialSettingChanged(bool _)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyAdvancedMaterialState();
        else
            Dispatcher.UIThread.Post(ApplyAdvancedMaterialState);
    }

    private void OnAdvancedMaterialSurfaceStateChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
            RequestAdvancedMaterialClipUpdate();
        else
            Dispatcher.UIThread.Post(RequestAdvancedMaterialClipUpdate);
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) =>
        RequestAdvancedMaterialClipUpdate();

    private void OnHomeworkScrollOffsetChanged(object? sender, EventArgs e) =>
        RequestAdvancedMaterialClipUpdate();

    private void OnHomeworkTransformPropertyChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e) =>
        RequestAdvancedMaterialClipUpdate();

    /// <summary>
    /// 保留主界面原有底色和背景图片。有背景图片时整层保持不透明，材质区域用模糊副本模拟；
    /// 没有背景图片时才在材质控件所在区域镂空。原生后端不可用时不会产生任何镂空。
    /// </summary>
    private void ApplyAdvancedMaterialState()
    {
        UpdateMaterialBackgroundOverlayVisibility();
        RequestAdvancedMaterialClipUpdate();
    }

    /// <summary>
    /// 合并同一帧内的多次刷新请求，避免滚动或动画时重复重建背景裁剪几何。
    /// </summary>
    private void RequestAdvancedMaterialClipUpdate()
    {
        if (!IsAdvancedMaterialActive)
        {
            _advancedMaterialClipUpdateQueued = false;
            ClearAdvancedMaterialClip();
            return;
        }

        if (_advancedMaterialClipUpdateQueued)
            return;

        _advancedMaterialClipUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _advancedMaterialClipUpdateQueued = false;
            if (!IsAdvancedMaterialActive)
            {
                ClearAdvancedMaterialClip();
                return;
            }

            UpdateAdvancedMaterialClip();
        });
    }

    private void ClearAdvancedMaterialClip()
    {
        MainViewBackgroundHost.Clip = null;
        MainViewMaterialBackgroundHost.Clip = null;
        MainViewMaterialBackgroundHost.Opacity = 0;
    }

    private void UpdateAdvancedMaterialClip()
    {
        var backgroundBounds = new Rect(MainViewBackgroundLayer.Bounds.Size);
        if (backgroundBounds.Width <= 0 || backgroundBounds.Height <= 0)
            return;

        // 没有背景图片时，背景层需要“完整矩形减去洞”；
        // 有背景图片时，材质图片层需要“所有洞的并集”。
        // 两个层填满同一个父面板，因此可以共用同一套坐标。
        var holes = new GeometryGroup { FillRule = FillRule.NonZero };
        var contentViewport = GetBackgroundBounds(HomeworkContentHost);

        foreach (var surface in AdvancedMaterialSurface.GetLoadedSurfaces())
        {
            // 只有原生材质真正显示时才需要镂空；回退画笔会覆盖在正常背景之上。
            if (!surface.IsEffectivelyVisible || !surface.IsNativeMaterialActive)
                continue;
            if (surface.Bounds.Width <= 0 || surface.Bounds.Height <= 0)
                continue;

            var topLeft = surface.TranslatePoint(new Point(0, 0), MainViewBackgroundLayer);
            if (topLeft is null)
                continue;

            var surfaceBounds = new Rect(topLeft.Value, surface.Bounds.Size);
            if (!surfaceBounds.Intersects(backgroundBounds))
                continue;

            var radius = GetMaxCornerRadius(surface.CornerRadius);
            Geometry hole = new RectangleGeometry
            {
                Rect = surfaceBounds,
                RadiusX = radius,
                RadiusY = radius
            };

            // 作业卡片位于可滚动的内容宿主内，洞也要裁剪到宿主可见范围，
            // 避免滚出视口的卡片在上方或下方的主界面背景上留下透明区域。
            if (contentViewport is { } viewport && HomeworkContentHost.IsVisualAncestorOf(surface))
            {
                if (!surfaceBounds.Intersects(viewport))
                    continue;

                hole = new CombinedGeometry(
                    GeometryCombineMode.Intersect,
                    hole,
                    new RectangleGeometry(viewport));
            }

            holes.Children.Add(hole);
        }

        if (holes.Children.Count == 0)
        {
            ClearAdvancedMaterialClip();
            return;
        }

        // 有应用内背景图片时，材质区域完全由叠加的模糊背景图模拟。
        // 不透明背景层保持完整，避免任何情况下透出窗口背后的桌面。
        if (HasMaterialBackgroundImage)
        {
            MainViewBackgroundHost.Clip = null;
            MainViewMaterialBackgroundHost.Clip = holes;
            UpdateMaterialBackgroundOverlayVisibility();
            return;
        }

        // 没有背景图片时保留原生材质：在背景层上为材质区域打洞。
        MainViewBackgroundHost.Clip = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(backgroundBounds),
            holes);
        MainViewMaterialBackgroundHost.Clip = null;
        MainViewMaterialBackgroundHost.Opacity = 0;
    }

    private bool HasMaterialBackgroundImage =>
        MainViewMaterialBackgroundImage.Source is not null;

    /// <summary>
    /// 有背景图片时，在材质区域显示它的模糊副本；没有图片时保持原生材质。
    /// </summary>
    private void UpdateMaterialBackgroundOverlayVisibility()
    {
        var show = IsAdvancedMaterialActive
                   && HasMaterialBackgroundImage
                   && MainViewMaterialBackgroundHost.Clip is not null;
        // 保持控件始终参与布局，只切换透明度，避免隐藏控件首次显示时
        // 尚未完成布局而导致整层不渲染。
        MainViewMaterialBackgroundHost.Opacity = show ? 1 : 0;
    }

    private Rect? GetBackgroundBounds(Visual visual)
    {
        var topLeft = visual.TranslatePoint(new Point(0, 0), MainViewBackgroundLayer);
        return topLeft is null ? null : new Rect(topLeft.Value, visual.Bounds.Size);
    }

    private static double GetMaxCornerRadius(CornerRadius cornerRadius) =>
        Math.Max(
            Math.Max(cornerRadius.TopLeft, cornerRadius.TopRight),
            Math.Max(cornerRadius.BottomRight, cornerRadius.BottomLeft));

    private void OnBackgroundImageSettingChanged(bool _)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyBackgroundImage();
        else
            Dispatcher.UIThread.Post(ApplyBackgroundImage);
    }

    private void OnBackgroundImageOpacityChanged(double opacity)
    {
        if (Dispatcher.UIThread.CheckAccess())
            SetBackgroundImageOpacity(opacity);
        else
            Dispatcher.UIThread.Post(() => SetBackgroundImageOpacity(opacity));
    }

    private void SetBackgroundImageOpacity(double opacity)
    {
        var clamped = Math.Clamp(opacity, 0, 1);
        MainViewBackgroundImage.Opacity = clamped;
        MainViewMaterialBackgroundImage.Opacity = clamped;
        UpdateMaterialBackgroundOverlayVisibility();
    }

    private void OnBackgroundImageBlurChanged(double blur)
    {
        if (Dispatcher.UIThread.CheckAccess())
            SetBackgroundImageBlur(blur);
        else
            Dispatcher.UIThread.Post(() => SetBackgroundImageBlur(blur));
    }

    private void SetBackgroundImageBlur(double blur)
    {
        var radius = Math.Clamp(blur, 0, 30);
        if (radius <= 0)
        {
            MainViewBackgroundImage.Effect = null;
        }
        else
        {
            _backgroundImageBlurEffect.Radius = radius;
            if (!ReferenceEquals(MainViewBackgroundImage.Effect, _backgroundImageBlurEffect))
                MainViewBackgroundImage.Effect = _backgroundImageBlurEffect;
        }

        // 材质区域即使背景图片本身没有模糊，也保留磨砂质感。
        _materialBackgroundImageBlurEffect.Radius =
            Math.Clamp(Math.Max(radius, MaterialBackgroundImageMinBlur), 0, 30);
        if (!ReferenceEquals(MainViewMaterialBackgroundImage.Effect, _materialBackgroundImageBlurEffect))
            MainViewMaterialBackgroundImage.Effect = _materialBackgroundImageBlurEffect;
    }

    /// <summary>
    /// 按当前设置加载或清除主界面背景图片。图片不显示时释放旧位图，避免继续占用文件。
    /// </summary>
    private void ApplyBackgroundImage()
    {
        // 切换图片期间立即恢复不透明背景，避免旧的材质孔洞短暂透出桌面。
        MainViewBackgroundHost.Clip = null;
        MainViewBackgroundImage.IsVisible = false;
        MainViewBackgroundImage.Source = null;
        MainViewMaterialBackgroundHost.Opacity = 0;
        MainViewMaterialBackgroundImage.Source = null;
        SetBackgroundImageOpacity(AppSettings.Instance.MainViewBackgroundImageOpacity.Value);
        SetBackgroundImageBlur(AppSettings.Instance.MainViewBackgroundImageBlur.Value);

        _backgroundImageBitmap?.Dispose();
        _backgroundImageBitmap = null;

        if (!AppSettings.Instance.HasMainViewBackgroundImage.Value)
        {
            RequestAdvancedMaterialClipUpdate();
            return;
        }

        var path = AppSettings.BackgroundImagePath;
        if (!File.Exists(path))
        {
            _logger.Warning("主界面背景图片不存在: {Path}", path);
            RequestAdvancedMaterialClipUpdate();
            return;
        }

        try
        {
            using var stream = File.OpenRead(path);
            _backgroundImageBitmap = new Bitmap(stream);
            MainViewBackgroundImage.Source = _backgroundImageBitmap;
            MainViewBackgroundImage.IsVisible = true;
            MainViewMaterialBackgroundImage.Source = _backgroundImageBitmap;
            _logger.Information("主界面背景图片已加载: {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "加载主界面背景图片失败: {Path}", path);
        }

        RequestAdvancedMaterialClipUpdate();
    }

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

    private void DateButton_OnClick(object? sender, RoutedEventArgs e)
    {
        CalendarPopup.IsOpen = true;
    }

    private void Calendar_OnSelectedDatesChanged(object? sender, SelectionChangedEventArgs e)
    {
        Date = Calendar.SelectedDate.HasValue
            ? DateOnly.FromDateTime(Calendar.SelectedDate.Value)
            : Date;
    }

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

    private void SetMainDrawerState(MainDrawerState state)
    {
        if (_mainDrawerState == state)
            return;

        _mainDrawerState = state;
        _logger.Debug("主抽屉状态切换为: {State}", state);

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

    private void TimeMachine_OnSelectedSnapshotChanged(SnapshotInfo? snapshot)
    {
        UpdateTimeMachineSelection(snapshot);

        // 控件重载 ItemsSource 时也会触发该事件，只有时光机打开后才切换主内容区。
        // 替换/合并动画进行期间不处理新的预览目标，避免两套动画同时修改内容。
        if (_timeMachineState != TimeMachineState.Opened || _isTimeMachineActionInProgress)
            return;

        _pendingPreviewSnapshot = snapshot;
        _hasPendingPreviewSnapshot = true;

        // 松手后立刻显示等待浮层，不等待防抖计时器或异步加载开始。
        ShowPreviewSelectionLoading();

        // 快速滚动轮盘时不要每个选中项都重建内容；等选中状态稳定后再处理。
        if (!_isPreviewTransitionRunning)
            SchedulePreviewTransition();
    }

    private void SchedulePreviewTransition()
    {
        if (_previewDebounceTimer is null)
            return;

        _previewDebounceTimer.Stop();
        _previewDebounceTimer.Start();
    }

    private void PreviewDebounceTimer_OnTick(object? sender, EventArgs e)
    {
        _previewDebounceTimer?.Stop();

        if (_timeMachineState != TimeMachineState.Opened ||
            !_hasPendingPreviewSnapshot)
        {
            HidePreviewSelectionLoading();
            return;
        }

        // 上一段预览仍在加载时，由加载循环继续处理等待目标，
        // 期间保持松手时出现的等待浮层。
        if (_isPreviewTransitionRunning)
            return;

        // 交给 ProcessPreviewTransitionsAsync 内部的加载流程继续维持浮层；
        // 这里先收起松手提示，避免动画阶段仍然显示“正在加载”。
        HidePreviewSelectionLoading();
        _ = ProcessPreviewTransitionsAsync();
    }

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

    /// <summary>
    /// 显示主内容区的等待浮层。多个加载重叠时由计数控制，最后一个加载结束后才隐藏。
    /// </summary>
    private void BeginHomeworkLoading()
    {
        _homeworkLoadingCount++;
        UpdateHomeworkLoadingOverlay();
    }

    private void EndHomeworkLoading()
    {
        if (_homeworkLoadingCount > 0)
            _homeworkLoadingCount--;

        UpdateHomeworkLoadingOverlay();
    }

    /// <summary>
    /// 轮盘松手后立即显示等待浮层。此时预览还有防抖等待，尚未真正开始加载，
    /// 但用户需要马上得到“正在处理”的反馈。
    /// </summary>
    private void ShowPreviewSelectionLoading()
    {
        _previewSelectionLoading = true;
        UpdateHomeworkLoadingOverlay();
    }

    private void HidePreviewSelectionLoading()
    {
        _previewSelectionLoading = false;
        UpdateHomeworkLoadingOverlay();
    }

    private void UpdateHomeworkLoadingOverlay()
    {
        var isVisible = _homeworkLoadingCount > 0 || _previewSelectionLoading;
        HomeworkLoadingRing.IsActive = isVisible;
        HomeworkLoadingOverlay.IsVisible = isVisible;
    }

    private async Task<Homework?> LoadSnapshotHomeworkWithLoadingAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        BeginHomeworkLoading();
        try
        {
            return await GetSnapshotHomeworkAsync(filePath).WaitAsync(cancellationToken);
        }
        finally
        {
            EndHomeworkLoading();
        }
    }

    private async Task<Homework?> LoadCurrentHomeworkWithLoadingAsync(
        CancellationToken cancellationToken = default)
    {
        BeginHomeworkLoading();
        try
        {
            return await _storageService.LoadAsync(Date).WaitAsync(cancellationToken);
        }
        finally
        {
            EndHomeworkLoading();
        }
    }

    /// <summary>
    /// 异步加载指定快照并在主内容区显示。打开时光机时从当前作业回到选中的快照，
    /// 因此按反向差异播放动画。加载期间用户可以继续操作时光机。
    /// </summary>
    private async Task PreviewTimeMachineSnapshotAsync(SnapshotInfo? snapshot)
    {
        if (snapshot is null)
        {
            RestoreCurrentHomeworkContent();
            return;
        }

        var homework = await LoadSnapshotHomeworkWithLoadingAsync(snapshot.FilePath);
        if (homework is null)
        {
            _logger.Warning("预览快照失败，无法加载: {Snapshot}", snapshot.FilePath);
            if (_timeMachineState == TimeMachineState.Opened &&
                Equals(TimeMachine.SelectedSnapshot, snapshot))
                RestoreCurrentHomeworkContent();
            return;
        }

        // 加载期间用户可能已关闭时光机、切换了选择，或已经开始新的预览切换。
        if (_timeMachineState != TimeMachineState.Opened ||
            _hasPendingPreviewSnapshot ||
            _isPreviewTransitionRunning ||
            !Equals(TimeMachine.SelectedSnapshot, snapshot))
            return;

        ShowHomeworkContentWithDiff(homework, reverse: true);
        _previewedSnapshot = snapshot;
        _previewedSnapshotIndex = FindSnapshotIndex(snapshot);
        PreloadSnapshotNeighbors(_previewedSnapshotIndex);
    }

    /// <summary>
    /// 获取快照的加载任务。同一路径只读取一次，异步任务本身也会被缓存。
    /// </summary>
    private Task<Homework?> GetSnapshotHomeworkAsync(string filePath)
    {
        if (_snapshotHomeworkCache.TryGetValue(filePath, out var cachedTask))
            return cachedTask;

        var loadTask = _storageService.LoadFromFileAsync(filePath);
        _snapshotHomeworkCache[filePath] = loadTask;
        return loadTask;
    }

    /// <summary>
    /// 预加载相邻快照，让下一次滚动选择可以立即显示。
    /// </summary>
    private void PreloadSnapshotNeighbors(int index)
    {
        var snapshots = TimeMachine.Snapshots;
        if (index < 0 || index >= snapshots.Count)
            return;

        var start = Math.Max(0, index - 1);
        var end = Math.Min(snapshots.Count - 1, index + 1);
        for (var i = start; i <= end; i++)
            _ = GetSnapshotHomeworkAsync(snapshots[i].FilePath);
    }

    /// <summary>
    /// 处理等待中的预览切换。连续切换时只保留最后一个目标。
    /// </summary>
    private async Task ProcessPreviewTransitionsAsync()
    {
        if (_isPreviewTransitionRunning)
            return;

        _isPreviewTransitionRunning = true;
        var cts = new CancellationTokenSource();
        _previewTransitionCts = cts;
        var token = cts.Token;

        try
        {
            while (_hasPendingPreviewSnapshot)
            {
                token.ThrowIfCancellationRequested();

                var target = _pendingPreviewSnapshot;
                _pendingPreviewSnapshot = null;
                _hasPendingPreviewSnapshot = false;

                // 松手提示到此结束，后续由具体的加载操作接管浮层。
                HidePreviewSelectionLoading();

                if (Equals(target, _previewedSnapshot))
                    continue;

                var targetIndex = target is null ? -1 : FindSnapshotIndex(target);
                if (target is null || targetIndex < 0)
                {
                    // 没有可预览的快照时回到实际保存的作业内容。当前内容若是快照，
                    // 目标内容更新，因此按正向差异播放动画。
                    var currentHomework = await LoadCurrentHomeworkWithLoadingAsync(token);
                    token.ThrowIfCancellationRequested();
                    ShowHomeworkContentWithDiff(
                        currentHomework ?? new Homework(Date, []), reverse: false);
                    _previewedSnapshot = null;
                    _previewedSnapshotIndex = -1;
                    continue;
                }

                var homework = await LoadSnapshotHomeworkWithLoadingAsync(target.FilePath, token);
                if (homework is null)
                {
                    _logger.Warning("预览快照失败，无法加载: {Snapshot}", target.FilePath);
                    continue;
                }

                // 加载期间又选中了别的快照时，跳过这个中间目标，直接处理最新目标。
                if (_hasPendingPreviewSnapshot && !Equals(_pendingPreviewSnapshot, target))
                    continue;

                // 回到更早的快照时反向播放差异动画；前往更新的快照时正向播放。
                // 反向时，目标中缺失的作业表现为“撤销新增”向右滑出，
                // 目标中重新出现的作业表现为“撤销删除”从左侧滑入。
                // 当前内容若仍是实际作业（索引为 -1），所有快照都早于它。
                var reverse = _previewedSnapshotIndex < 0 ||
                              targetIndex < _previewedSnapshotIndex;
                ShowHomeworkContentWithDiff(homework, reverse);

                _previewedSnapshot = target;
                _previewedSnapshotIndex = targetIndex;
                PreloadSnapshotNeighbors(targetIndex);
            }
        }
        catch (OperationCanceledException)
        {
            // 关闭时光机或执行替换/合并时会取消正在进行的预览加载。
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "切换时光机预览失败");
        }
        finally
        {
            // 循环结束、取消或异常时，不能把松手提示遗留在界面上。
            HidePreviewSelectionLoading();

            _isPreviewTransitionRunning = false;
            if (ReferenceEquals(_previewTransitionCts, cts))
            {
                _previewTransitionCts = null;
                cts.Dispose();
            }

            // 关闭后立刻重新打开等极端情况下，继续处理等待中的目标。
            if (_timeMachineState == TimeMachineState.Opened && _hasPendingPreviewSnapshot)
                _ = ProcessPreviewTransitionsAsync();
        }
    }

    /// <summary>
    /// 立即显示作业内容。
    /// </summary>
    private void ShowHomeworkContentImmediately(Homework homework)
    {
        // 直接展示会让正在进行的异步恢复或旧内容动画结果失效。
        _homeworkContentVersion++;
        HomeworkPanel.DisplayHomework(homework);
    }

    /// <summary>
    /// 显示作业内容，并按与当前内容的差异播放作业项动画。
    /// </summary>
    /// <param name="homework">要显示的新内容。</param>
    /// <param name="reverse">
    /// 新内容是否早于当前内容。为 true 时表示回到过去的快照，动画方向反转。
    /// </param>
    private void ShowHomeworkContentWithDiff(Homework homework, bool reverse)
    {
        // 直接展示会让正在进行的异步恢复或旧动画结果失效。
        _homeworkContentVersion++;
        HomeworkPanel.DisplayHomeworkWithDiff(homework, reverse);
    }

    /// <summary>
    /// 把主内容区恢复为当前日期实际保存的作业。
    /// </summary>
    private void RestoreCurrentHomeworkContent() =>
        ShowHomeworkContentImmediately(_storageService.Load(Date) ?? new Homework(Date, []));

    private void CancelPreviewTransitions()
    {
        _previewDebounceTimer?.Stop();
        HidePreviewSelectionLoading();

        if (_isPreviewTransitionRunning)
        {
            _previewTransitionCts?.Cancel();
        }
        else
        {
            _previewTransitionCts?.Dispose();
            _previewTransitionCts = null;
        }

        _pendingPreviewSnapshot = null;
        _hasPendingPreviewSnapshot = false;
    }

    private int FindSnapshotIndex(SnapshotInfo snapshot)
    {
        var snapshots = TimeMachine.Snapshots;
        for (var i = 0; i < snapshots.Count; i++)
        {
            if (string.Equals(snapshots[i].FilePath, snapshot.FilePath, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    #endregion

    private void AddHomeworkButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _logger.Information("用户点击了添加作业按钮，打开主抽屉");
        OpenMainDrawer();
    }

    private void MinimizeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        WindowMinimized?.Invoke(this, EventArgs.Empty);
    }

    private async void ShareButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var homework = _storageService.Load(Date);
        if (homework is null) return;

        ExportFormat? exportFormat = null;
        var formatPanel = new StackPanel { Spacing = 8, Margin = new Avalonia.Thickness(0, 8, 0, 0) };
        var imageBtn = new Button { Content = "导出为图片", HorizontalAlignment = HorizontalAlignment.Stretch };
        var pdfBtn = new Button { Content = "导出为 PDF", HorizontalAlignment = HorizontalAlignment.Stretch };
        var qrBtn = new Button { Content = "通过二维码导出到其它设备", HorizontalAlignment = HorizontalAlignment.Stretch };
        var formatDialog = new FAContentDialog()
        {
            Title = "选择导出格式",
            Content = formatPanel,
            CloseButtonText = "取消"
        };
        imageBtn.Click += (_, _) => { exportFormat = ExportFormat.Image; formatDialog.Hide(); };
        pdfBtn.Click += (_, _) => { exportFormat = ExportFormat.Pdf; formatDialog.Hide(); };
        qrBtn.Click += (_, _) => { exportFormat = ExportFormat.QrCode; formatDialog.Hide(); };
        formatDialog.CloseButtonClick += (_, _) => { formatDialog.Hide(); };
        formatPanel.Children.Add(new TextBlock { Text = "请选择要导出的文件格式：" });
        formatPanel.Children.Add(imageBtn);
        formatPanel.Children.Add(pdfBtn);
        formatPanel.Children.Add(qrBtn);
        await formatDialog.ShowAsync(this);

        if (exportFormat is null) return;

        try
        {
            if (exportFormat == ExportFormat.Image)
            {
                var outputPath = $"Outputs/{Date:yyyy-MM-dd}_{DateTime.Now:HH-mm-ss}.png";
                HomeworkImageService.SaveHomeworkImage(homework, outputPath);
                ShowSuccess("图片已导出", Path.GetFullPath(outputPath));
                await ShowExportResultDialog(outputPath, isImage: true);
            }
            else if (exportFormat == ExportFormat.Pdf)
            {
                var outputPath = $"Outputs/{Date:yyyy-MM-dd}_{DateTime.Now:HH-mm-ss}.pdf";
                var pdfService = new UafPdfService();
                pdfService.InitializeFonts();
                var pdfBytes = pdfService.GeneratePdfFromHomework(homework);
                var fullPath = Path.GetFullPath(outputPath);
                var directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);
                await File.WriteAllBytesAsync(fullPath, pdfBytes);
                ShowSuccess("PDF 已导出", fullPath);
                await ShowExportResultDialog(outputPath, isImage: false);
            }
            else if (exportFormat == ExportFormat.QrCode)
            {
                var outputPath = $"Outputs/{Date:yyyy-MM-dd}_{DateTime.Now:HH-mm-ss}.png";
                var qrOutputPath = HomeworkQrCodeService.GenerateQrCode(homework, outputPath);
                if (qrOutputPath is null)
                {
                    ShowError("二维码导出失败", "作业数据量过大，超出了二维码的存储上限，请尝试减少作业条目数量。",
                        TimeSpan.Zero);
                    var errorDialog = new FAContentDialog()
                    {
                        Title = "二维码导出失败",
                        Content = "作业数据量过大，超出了二维码的存储上限，请尝试减少作业条目数量。",
                        CloseButtonText = "关闭"
                    };
                    errorDialog.CloseButtonClick += (_, _) => errorDialog.Hide();
                    await errorDialog.ShowAsync(this);
                }
                else
                {
                    ShowSuccess("二维码已导出", Path.GetFullPath(qrOutputPath));
                    await ShowQrCodeDialog(qrOutputPath);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出作业失败，格式: {Format}", exportFormat);
            ShowError("导出失败", ex.Message, TimeSpan.Zero);
        }
    }

    private async Task ShowExportResultDialog(string outputPath, bool isImage)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var dialog = new FAContentDialog()
        {
            Title = "作业分享",
            Content = $"今日作业已保存到 {fullPath}，请自行查看或点击复制{(isImage ? "图片" : "文件路径")}。",
            PrimaryButtonText = "打开",
            SecondaryButtonText = "复制",
            CloseButtonText = "关闭"
        };
        dialog.PrimaryButtonClick += (_, _) =>
        {
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "xdg-open",
                        Arguments = fullPath,
                        UseShellExecute = false
                    });
                }
                else if (OperatingSystem.IsMacOS())
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "open",
                        Arguments = fullPath,
                        UseShellExecute = false
                    });
                }
                else
                {
                    Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "打开文件失败: {Path}", fullPath);
                ShowError("打开文件失败", ex.Message, TimeSpan.Zero);
            }
            dialog.Hide();
        };
        if (isImage)
        {
            dialog.SecondaryButtonClick += async (_, _) =>
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is null) return;
                _clipboardBitmap?.Dispose();
                _clipboardBitmap = new Bitmap(outputPath);
                await clipboard.SetBitmapAsync(_clipboardBitmap);
                await clipboard.FlushAsync();
                dialog.Hide();
            };
        }
        else
        {
            dialog.SecondaryButtonClick += async (_, _) =>
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is not null)
                {
                    await clipboard.SetTextAsync(fullPath);
                }
                dialog.Hide();
            };
        }
        dialog.CloseButtonClick += (_, _) => { dialog.Hide(); };
        await dialog.ShowAsync(this);
    }

    private async Task ShowQrCodeDialog(string qrCodePath)
    {
        var fullPath = Path.GetFullPath(qrCodePath);
        var qrBitmap = new Bitmap(fullPath);
        var image = new Image
        {
            Source = qrBitmap,
            Width = 300,
            Height = 300,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var dialog = new FAContentDialog()
        {
            Title = "二维码导出",
            Content = image,
            PrimaryButtonText = "复制",
            CloseButtonText = "关闭"
        };
        dialog.PrimaryButtonClick += async (_, _) =>
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetBitmapAsync(qrBitmap);
                await clipboard.FlushAsync();
            }
            dialog.Hide();
        };
        dialog.CloseButtonClick += (_, _) => { dialog.Hide(); };
        await dialog.ShowAsync(this);
    }

    private void AutoScrollButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _isAutoScrollEnabled = !_isAutoScrollEnabled;

        HomeworkPanel.IsAutoScrollEnabled = _isAutoScrollEnabled;

        AutoScrollIcon.Symbol = _isAutoScrollEnabled ? FASymbol.Pause : FASymbol.ChevronDown;
        ToolTip.SetTip(AutoScrollButton, _isAutoScrollEnabled ? "停止自动滚动" : "自动滚动");
        _logger.Debug("自动滚动状态切换为: {Enabled}", _isAutoScrollEnabled);
    }

    private void FreezeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        // 长按解冻完成后，同一次按住松开时触发的 Click 需要吞掉
        if (_suppressFreezeClick)
        {
            _suppressFreezeClick = false;
            return;
        }

        // 冻结状态下只能长按解冻，普通点击不生效
        if (_isFrozen)
            return;

        SetFrozen(true);
    }

    private void SetFrozen(bool frozen)
    {
        var homework = _storageService.Load(Date) ?? new Homework(Date, []);
        homework.Frozen = frozen;
        _storageService.Save(homework);
        _logger.Information("作业冻结状态切换为: {Frozen}", frozen);
        HomeworkPanel.IsFrozen = frozen;
    }

    #region 冻结长按解冻

    private void FreezeButton_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _suppressFreezeClick = false;

        if (!_isFrozen)
            return;

        if (!e.GetCurrentPoint(FreezeButton).Properties.IsLeftButtonPressed)
            return;

        // 显式捕获到按钮，确保按住后移出按钮再松开也能收到 Released / CaptureLost
        e.Pointer.Capture(FreezeButton);
        StartFreezeHold();
    }

    private void FreezeButton_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isFreezeHoldActive)
            return;

        // 松开时刚好达到时长，即使定时器还没来得及 tick，也按完成处理
        if (_freezeHoldStopwatch.Elapsed >= FreezeHoldDuration)
        {
            CompleteFreezeHold();
            return;
        }

        // 提前松开：取消本次解冻，并吞掉随后可能触发的普通点击
        CancelFreezeHold();
        _suppressFreezeClick = true;
    }

    private void FreezeButton_OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        CancelFreezeHold();
        _suppressFreezeClick = false;
    }

    private void StartFreezeHold()
    {
        _freezeHoldTimer ??= CreateFreezeHoldTimer();
        _freezeHoldTimer.Stop();
        _freezeHoldStopwatch.Restart();

        FreezeProgressRing.IsActive = true;
        SetFreezeProgressImmediate(0);

        _isFreezeHoldActive = true;
        _freezeHoldTimer.Start();
    }

    private DispatcherTimer CreateFreezeHoldTimer()
    {
        // 用 Render 优先级按帧更新圆环，Stopwatch 负责计算真实进度
        var timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        timer.Tick += FreezeHoldTimer_OnTick;
        return timer;
    }

    private void FreezeHoldTimer_OnTick(object? sender, EventArgs e)
    {
        var elapsed = _freezeHoldStopwatch.Elapsed;
        if (elapsed >= FreezeHoldDuration)
        {
            CompleteFreezeHold();
            return;
        }

        SetFreezeProgressImmediate(
            elapsed.TotalMilliseconds / FreezeHoldDuration.TotalMilliseconds * 100);
    }

    private void CompleteFreezeHold()
    {
        _freezeHoldTimer?.Stop();
        _freezeHoldStopwatch.Stop();
        _isFreezeHoldActive = false;

        // 让圆环先以填满状态渲染一帧，再在下一轮消息循环中隐藏
        SetFreezeProgressImmediate(99.99);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isFreezeHoldActive)
                HideFreezeProgressRing();
        }, DispatcherPriority.Background);

        SetFrozen(false);

        // 本次按住松开时 Button 仍会触发 Click，吞掉它，避免解冻后立刻又冻结
        _suppressFreezeClick = true;
    }

    private void CancelFreezeHold()
    {
        _freezeHoldTimer?.Stop();
        _freezeHoldStopwatch.Stop();
        _isFreezeHoldActive = false;
        HideFreezeProgressRing();
    }

    private void HideFreezeProgressRing()
    {
        FreezeProgressRing.IsActive = false;
        FreezeProgressRing.Value = 0;
    }

    /// <summary>
    /// FAProgressRing 对 Value 的增加内置了固定 2s 动画，无法通过公开属性调整。
    /// 先设到 100 再设回目标值，可以让圆环立即跳到目标进度，由外部计时器控制填充速度。
    /// </summary>
    private void SetFreezeProgressImmediate(double progress)
    {
        FreezeProgressRing.Value = 100;
        FreezeProgressRing.Value = progress;
    }

    #endregion

    private void ApplyFrozenState(bool frozen)
    {
        _isFrozen = frozen;
        AddHomeworkButton.IsEnabled = !frozen;
        RestoreButton.IsEnabled = !frozen;

        // 冻结提示色画在按钮下方的独立图层上。按钮自身的 Background 必须保持透明：
        // 给它设置背景画刷会覆盖 CompositionMaterial 的原生材质，导致 CMA 失效。
        FreezeButtonHighlight.IsVisible = frozen;
        // 前景色只影响图标，不会遮挡材质，可以继续随冻结状态切换。
        FreezeButton.Bind(ForegroundProperty, new DynamicResourceExtension(
            frozen ? "SystemFillColorAttentionBrush" : "TextFillColorPrimaryBrush"));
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

    private void GoBackTodayButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (Date == today)
            return;

        _logger.Information("回到今天: {Date}", today);
        Date = today;
    }
}
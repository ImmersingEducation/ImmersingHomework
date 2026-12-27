using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using ImmersingHomework.Enums;
using ImmersingHomework.Models;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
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

    private DesktopResidentDragMode _desktopResidentDragMode;
    private WindowEdge _desktopResidentDragEdge;
    private IPointer? _desktopResidentDragPointer;
    private IInputElement? _desktopResidentDragCapture;
    private PixelPoint _desktopResidentDragStartCursor;
    private PixelPoint _desktopResidentDragStartPosition;
    private Size _desktopResidentDragStartSize;
    private double _desktopResidentDragScaling = 1;

    /// <summary>桌面驻留窗口调整遮罩当前的拖动类型。</summary>
    private enum DesktopResidentDragMode
    {
        None,
        Move,
        Resize
    }

    /// <summary>
    /// 桌面驻留模式是否在启动时启用并已固定下来。运行期间修改设置不会改变该窗口形态，
    /// 且非 Windows 平台不支持桌面驻留模式。
    /// </summary>
    private readonly bool _isDesktopResidentMode =
        AppSettings.IsDesktopResidentSupported &&
        AppSettings.Instance.MainViewMode.Value == MainViewMode.DesktopResident;

    private bool IsDesktopResidentMode => _isDesktopResidentMode;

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

        // 窗口移动/缩放改为自己跟踪指针位置并直接更新窗口位置与尺寸。
        // Windows 10 21H2 上 Avalonia 的 BeginMoveDrag / BeginResizeDrag 在置底窗口上
        // 会受激活与重新置底影响（首次拖动失效、窗口中间无法拖动），这里不再走系统拖动循环。
        AddHandler(PointerMovedEvent, MainWindow_OnDesktopResidentPointerMoved,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, MainWindow_OnDesktopResidentPointerReleased,
            RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>
    /// 遮罩里的八方向按钮使用指针按下事件启动窗口缩放，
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

            BeginDesktopResidentDrag(e, DesktopResidentDragMode.Resize, edge, button);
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

        EndDesktopResidentDrag(saveChanges: false);
        SaveDesktopResidentBounds();
        _logger.Information("退出窗口调整模式，已保存窗口位置与尺寸");
    }

    private void WindowAdjustmentMoveSurface_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_isWindowAdjustmentMode || !IsDesktopResidentMode)
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        BeginDesktopResidentDrag(e, DesktopResidentDragMode.Move, null,
            WindowAdjustmentMoveSurface);
        e.Handled = true;
    }

    private void BeginDesktopResidentDrag(PointerPressedEventArgs e, DesktopResidentDragMode mode,
        WindowEdge? edge, IInputElement captureTarget)
    {
        if (_desktopResidentDragMode != DesktopResidentDragMode.None)
            return;

        var size = ClientSize;
        if (size.Width <= 0 || size.Height <= 0)
            size = Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0)
            return;

        _desktopResidentDragMode = mode;
        if (edge is { } resizeEdge)
            _desktopResidentDragEdge = resizeEdge;
        _desktopResidentDragPointer = e.Pointer;
        _desktopResidentDragCapture = captureTarget;
        _desktopResidentDragStartCursor = GetDesktopResidentCursorPosition();
        _desktopResidentDragStartPosition = Position;
        _desktopResidentDragStartSize = size;
        _desktopResidentDragScaling = RenderScaling > 0 ? RenderScaling : 1;

        // PointerCaptureLost 是直接路由事件，只会在实际持有捕获的元素上触发。
        captureTarget.AddHandler(PointerCaptureLostEvent, MainWindow_OnDesktopResidentPointerCaptureLost,
            RoutingStrategies.Direct);
        e.Pointer.Capture(captureTarget);
    }

    private void MainWindow_OnDesktopResidentPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_desktopResidentDragMode == DesktopResidentDragMode.None ||
            !ReferenceEquals(e.Pointer, _desktopResidentDragPointer))
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            EndDesktopResidentDrag(saveChanges: true);
            e.Handled = true;
            return;
        }

        var cursor = GetDesktopResidentCursorPosition();
        var dx = cursor.X - _desktopResidentDragStartCursor.X;
        var dy = cursor.Y - _desktopResidentDragStartCursor.Y;

        if (_desktopResidentDragMode == DesktopResidentDragMode.Move)
        {
            var newX = _desktopResidentDragStartPosition.X + dx;
            var newY = _desktopResidentDragStartPosition.Y + dy;
            var newPosition = new PixelPoint(newX, newY);
            if (!TrySetDesktopResidentNativeBounds(newX, newY, null, null) && Position != newPosition)
                Position = newPosition;
        }
        else
        {
            UpdateDesktopResidentResize(dx, dy);
        }

        e.Handled = true;
    }

    private void UpdateDesktopResidentResize(int dx, int dy)
    {
        var (directionX, directionY) = GetDesktopResidentResizeDirection(_desktopResidentDragEdge);
        var scaling = _desktopResidentDragScaling;

        var startLeft = (double)_desktopResidentDragStartPosition.X;
        var startTop = (double)_desktopResidentDragStartPosition.Y;
        var left = startLeft;
        var top = startTop;
        var startWidth = _desktopResidentDragStartSize.Width * scaling;
        var startHeight = _desktopResidentDragStartSize.Height * scaling;
        var width = startWidth;
        var height = startHeight;

        var minWidth = DesktopResidentMinWidth * scaling;
        var minHeight = DesktopResidentMinHeight * scaling;
        var maxWidth = DesktopResidentMaxSize * scaling;
        var maxHeight = DesktopResidentMaxSize * scaling;

        if (directionX < 0)
        {
            var proposed = startWidth - dx;
            if (proposed < minWidth)
            {
                width = minWidth;
                left = startLeft + startWidth - minWidth;
            }
            else if (proposed > maxWidth)
            {
                width = maxWidth;
                left = startLeft + startWidth - maxWidth;
            }
            else
            {
                width = proposed;
                left = startLeft + dx;
            }
        }
        else if (directionX > 0)
        {
            width = Math.Clamp(startWidth + dx, minWidth, maxWidth);
        }

        if (directionY < 0)
        {
            var proposed = startHeight - dy;
            if (proposed < minHeight)
            {
                height = minHeight;
                top = startTop + startHeight - minHeight;
            }
            else if (proposed > maxHeight)
            {
                height = maxHeight;
                top = startTop + startHeight - maxHeight;
            }
            else
            {
                height = proposed;
                top = startTop + dy;
            }
        }
        else if (directionY > 0)
        {
            height = Math.Clamp(startHeight + dy, minHeight, maxHeight);
        }

        var newX = (int)Math.Round(left);
        var newY = (int)Math.Round(top);
        var newPixelWidth = (int)Math.Round(width);
        var newPixelHeight = (int)Math.Round(height);
        if (TrySetDesktopResidentNativeBounds(newX, newY, newPixelWidth, newPixelHeight))
            return;

        var newWidth = width / scaling;
        var newHeight = height / scaling;
        if (Math.Abs(Width - newWidth) > 0.001)
            Width = newWidth;
        if (Math.Abs(Height - newHeight) > 0.001)
            Height = newHeight;

        var newPosition = new PixelPoint(newX, newY);
        if (Position != newPosition)
            Position = newPosition;
    }

    /// <summary>
    /// 直接同步设置原生窗口位置/尺寸，避免通过 Avalonia 布局属性异步生效导致拖动或缩放延迟。
    /// Avalonia 会在收到 WM_MOVE / WM_SIZE 后自行更新 Position、Width、Height。
    /// </summary>
    private bool TrySetDesktopResidentNativeBounds(int x, int y, int? width, int? height)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return false;

        var flags = NativeSwpNoZOrder | NativeSwpNoActivate;
        if (width is null || height is null)
            flags |= NativeSwpNoSize;
        return SetWindowPos(hwnd, IntPtr.Zero, x, y, width ?? 0, height ?? 0, flags);
    }

    private static (int X, int Y) GetDesktopResidentResizeDirection(WindowEdge edge) => edge switch
    {
        WindowEdge.West => (-1, 0),
        WindowEdge.NorthWest => (-1, -1),
        WindowEdge.North => (0, -1),
        WindowEdge.NorthEast => (1, -1),
        WindowEdge.East => (1, 0),
        WindowEdge.SouthEast => (1, 1),
        WindowEdge.South => (0, 1),
        WindowEdge.SouthWest => (-1, 1),
        _ => (0, 0)
    };

    private void MainWindow_OnDesktopResidentPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_desktopResidentDragMode == DesktopResidentDragMode.None ||
            !ReferenceEquals(e.Pointer, _desktopResidentDragPointer))
            return;

        EndDesktopResidentDrag(saveChanges: true);
        e.Handled = true;
    }

    private void MainWindow_OnDesktopResidentPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_desktopResidentDragMode == DesktopResidentDragMode.None ||
            !ReferenceEquals(e.Pointer, _desktopResidentDragPointer))
            return;

        // 开始拖动时把指针捕获从按钮内部的图标移到按钮本身，会产生一次捕获丢失，
        // 此时指针仍被当前拖动目标捕获，不应结束拖动。
        if (ReferenceEquals(e.Pointer.Captured, _desktopResidentDragCapture))
            return;

        EndDesktopResidentDrag(saveChanges: true);
    }

    private void EndDesktopResidentDrag(bool saveChanges)
    {
        if (_desktopResidentDragMode == DesktopResidentDragMode.None)
            return;

        var pointer = _desktopResidentDragPointer;
        var capture = _desktopResidentDragCapture;
        _desktopResidentDragMode = DesktopResidentDragMode.None;
        _desktopResidentDragPointer = null;
        _desktopResidentDragCapture = null;
        capture?.RemoveHandler(PointerCaptureLostEvent, MainWindow_OnDesktopResidentPointerCaptureLost);
        pointer?.Capture(null);

        if (saveChanges)
            SaveDesktopResidentBounds();
    }

    private static PixelPoint GetDesktopResidentCursorPosition()
    {
        if (OperatingSystem.IsWindows() && GetCursorPos(out var point))
            return new PixelPoint(point.X, point.Y);

        return default;
    }

    private const uint NativeSwpNoSize = 0x0001;
    private const uint NativeSwpNoZOrder = 0x0004;
    private const uint NativeSwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    #endregion
}

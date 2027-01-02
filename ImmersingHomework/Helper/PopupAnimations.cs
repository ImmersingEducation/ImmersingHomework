using System;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Serilog;

namespace ImmersingHomework.Helper;

/// <summary>
/// 为应用内所有 Popup 与 Flyout 统一提供出现 / 隐藏动画。
/// 通过全局监听 <see cref="Popup.IsOpenProperty"/> 与 <see cref="FlyoutBase.IsOpenProperty"/>，
/// 无需在每个弹层上单独配置；隐藏时先拦截关闭事件播放退场动画，再真正关闭弹层。
/// </summary>
public static class PopupAnimations
{
    private static readonly TimeSpan ShowDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan HideDuration = TimeSpan.FromMilliseconds(140);
    private const double SlideDistance = 8;

    private static readonly ILogger Logger = Log.ForContext(typeof(PopupAnimations));
    // Avalonia 的 Popup.Closing 是 internal 事件，只能通过反射挂接；
    // 它是唯一能在 Popup 真正销毁宿主之前拦截关闭、播放退场动画的入口。
    private static readonly MethodInfo? PopupClosingAddMethod =
        typeof(Popup).GetEvent("Closing", BindingFlags.Instance | BindingFlags.NonPublic)?.GetAddMethod(true);

    // 每个 Popup / Flyout 的动画状态挂在弱引用表里，随控件生命周期自动回收。
    private static readonly ConditionalWeakTable<Popup, AnimationState> PopupStates = new();
    private static readonly ConditionalWeakTable<PopupFlyoutBase, AnimationState> FlyoutStates = new();
    // 标记由 Flyout 持有的 Popup，避免被 Popup 的全局监听重复接管。
    private static readonly ConditionalWeakTable<Popup, object> FlyoutPopups = new();
    private static readonly object FlyoutPopupMarker = new();

    private static IDisposable? _popupSubscription;
    private static IDisposable? _flyoutSubscription;
    private static bool _initialized;

    /// <summary>
    /// 安装全局弹层动画监听。应在创建任何窗口之前调用一次。
    /// </summary>
    public static void Initialize()
    {
        if (_initialized)
            return;
        _initialized = true;

        _popupSubscription = Popup.IsOpenProperty.Changed.AddClassHandler<Popup>(OnPopupIsOpenChanged);
        _flyoutSubscription = FlyoutBase.IsOpenProperty.Changed.AddClassHandler<PopupFlyoutBase>(OnFlyoutIsOpenChanged);
    }

    private static void OnPopupIsOpenChanged(Popup popup, AvaloniaPropertyChangedEventArgs e)
    {
        if (!e.GetNewValue<bool>())
            return;

        // Flyout 内部的 Popup 由 Flyout 状态统一处理（隐藏动画需要先拦截 Flyout.Closing）。
        if (FlyoutPopups.TryGetValue(popup, out _))
            return;

        if (!PopupStates.TryGetValue(popup, out var state))
        {
            state = new AnimationState(popup, null);
            PopupStates.Add(popup, state);
            state.Attach();
        }

        state.PrepareShow();
    }

    private static void OnFlyoutIsOpenChanged(PopupFlyoutBase flyout, AvaloniaPropertyChangedEventArgs e)
    {
        if (!e.GetNewValue<bool>())
            return;

        var popup = flyout.Popup;
        FlyoutPopups.AddOrUpdate(popup, FlyoutPopupMarker);

        if (!FlyoutStates.TryGetValue(flyout, out var state))
        {
            state = new AnimationState(popup, flyout);
            FlyoutStates.Add(flyout, state);
            state.Attach();
        }

        state.PrepareShow();
    }

    /// <summary>
    /// 根据弹层的展开方向计算入场时的起始位移，使弹层从目标控件方向滑出、滑回。
    /// </summary>
    private static Point GetShowOffset(PlacementMode placement) => placement switch
    {
        PlacementMode.Top or PlacementMode.TopEdgeAlignedLeft or PlacementMode.TopEdgeAlignedRight
            => new Point(0, SlideDistance),
        PlacementMode.Right or PlacementMode.RightEdgeAlignedTop or PlacementMode.RightEdgeAlignedBottom
            => new Point(-SlideDistance, 0),
        PlacementMode.Left or PlacementMode.LeftEdgeAlignedTop or PlacementMode.LeftEdgeAlignedBottom
            => new Point(SlideDistance, 0),
        PlacementMode.Bottom or PlacementMode.BottomEdgeAlignedLeft or PlacementMode.BottomEdgeAlignedRight
            => new Point(0, -SlideDistance),
        PlacementMode.Center or PlacementMode.Custom
            => new Point(0, 0),
        // Pointer / AnchorAndGravity 等没有明确方向时统一从上方轻移入。
        _ => new Point(0, -SlideDistance * 0.75)
    };

    private sealed class AnimationState
    {
        private readonly Popup _popup;
        private readonly PopupFlyoutBase? _flyout;

        private Control? _control;
        private ITransform? _originalTransform;
        private double _originalOpacity = 1;
        private TranslateTransform? _translate;
        private Point _showOffset;

        private CancellationTokenSource? _animationCts;
        private bool _showStarted;
        private bool _isHiding;
        private bool _suppressClosing;
        private int _presentationVersion;

        public AnimationState(Popup popup, PopupFlyoutBase? flyout)
        {
            _popup = popup;
            _flyout = flyout;
        }

        private bool IsCurrentlyOpen => _flyout != null ? _flyout.IsOpen : _popup.IsOpen;

        public void Attach()
        {
            _popup.Closed += OnPopupClosed;

            if (_flyout != null)
            {
                _flyout.Closing += OnFlyoutClosing;
                _flyout.Closed += OnFlyoutClosed;
            }
            else if (PopupClosingAddMethod != null)
            {
                try
                {
                    PopupClosingAddMethod.Invoke(_popup, new object[] { new EventHandler<CancelEventArgs>(OnPopupClosing) });
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "挂接 Popup.Closing 事件失败，Popup 隐藏动画将不可用");
                }
            }
            else
            {
                Logger.Warning("未找到 Popup.Closing 事件，Popup 隐藏动画将不可用");
            }
        }

        public void PrepareShow()
        {
            var version = ++_presentationVersion;
            CancelAnimation();
            ResetVisual();

            var control = _popup.Child;
            if (control == null)
                return;

            _control = control;
            _originalOpacity = control.Opacity;
            _originalTransform = control.RenderTransform;
            _showOffset = GetShowOffset(_popup.Placement);

            if (_originalTransform == null)
            {
                _translate = new TranslateTransform(_showOffset.X, _showOffset.Y);
                control.RenderTransform = _translate;
            }
            else if (_originalTransform is Transform originalTransform)
            {
                // 保留子控件原有的变换，把位移动画挂在独立的一层上。
                // 把动画用的 TranslateTransform 放在第一位，确保动画系统操作的是这一层。
                var group = new TransformGroup();
                _translate = new TranslateTransform(_showOffset.X, _showOffset.Y);
                group.Children.Add(_translate);
                group.Children.Add(originalTransform);
                control.RenderTransform = group;
            }
            else
            {
                // TransformOperations（字符串形式的变换）无法与位移叠加，只播放透明度动画。
                _translate = null;
            }

            control.Opacity = 0;
            _showStarted = false;
            _isHiding = false;

            Dispatcher.UIThread.Post(() => StartShow(version), DispatcherPriority.Render);
        }

        private void StartShow(int version)
        {
            if (version != _presentationVersion)
                return;
            if (!IsCurrentlyOpen || _isHiding)
                return;

            var control = _control;
            if (control == null)
                return;

            _ = RunShowAsync(control);
        }

        private async Task RunShowAsync(Control control)
        {
            var start = CaptureAndCancelAnimation(control);
            var targetOpacity = _originalOpacity;
            var targetOffset = new Point(0, 0);

            var cts = new CancellationTokenSource();
            _animationCts = cts;
            _showStarted = true;
            _isHiding = false;

            try
            {
                var animation = CreateAnimation(
                    ShowDuration,
                    new CubicEaseOut(),
                    start,
                    (targetOpacity, targetOffset));
                var animationTask = animation.RunAsync(control, cts.Token);

                // 动画运行期间由动画绑定覆盖属性；提前把基准值设为终点，
                // 动画结束绑定移除时直接落到终点，避免先回退到初始值造成闪烁。
                control.Opacity = targetOpacity;
                if (_translate != null)
                {
                    _translate.X = targetOffset.X;
                    _translate.Y = targetOffset.Y;
                }

                await animationTask;

                if (cts.Token.IsCancellationRequested || !ReferenceEquals(_control, control))
                    return;
            }
            catch (OperationCanceledException)
            {
                // 被新的动画（例如快速关闭）取代，由新动画接管当前属性值。
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "弹层出现动画执行失败");
                if (!cts.Token.IsCancellationRequested && ReferenceEquals(_control, control))
                {
                    control.Opacity = targetOpacity;
                    if (_translate != null)
                    {
                        _translate.X = targetOffset.X;
                        _translate.Y = targetOffset.Y;
                    }
                }
            }
            finally
            {
                if (ReferenceEquals(_animationCts, cts))
                    _animationCts = null;
                cts.Dispose();
            }
        }

        private void OnPopupClosing(object? sender, CancelEventArgs e)
        {
            if (_suppressClosing)
                return;
            BeginHide(e);
        }

        private void OnFlyoutClosing(object? sender, CancelEventArgs e)
        {
            if (_suppressClosing)
                return;
            BeginHide(e);
        }

        private void BeginHide(CancelEventArgs e)
        {
            if (_isHiding)
            {
                e.Cancel = true;
                return;
            }

            if (!_showStarted)
                return;

            var control = _control;
            if (control == null)
                return;

            e.Cancel = true;
            _isHiding = true;
            _ = RunHideAsync(control);
        }

        private async Task RunHideAsync(Control control)
        {
            var start = CaptureAndCancelAnimation(control);
            var targetOpacity = 0d;
            var targetOffset = _showOffset;

            var cts = new CancellationTokenSource();
            _animationCts = cts;

            try
            {
                var animation = CreateAnimation(
                    HideDuration,
                    new CubicEaseIn(),
                    start,
                    (targetOpacity, targetOffset));
                var animationTask = animation.RunAsync(control, cts.Token);

                // 与出现动画同理：基准值提前设为终点，动画结束后不会回退闪一下。
                control.Opacity = targetOpacity;
                if (_translate != null)
                {
                    _translate.X = targetOffset.X;
                    _translate.Y = targetOffset.Y;
                }

                await animationTask;

                if (cts.Token.IsCancellationRequested || !ReferenceEquals(_control, control))
                    return;

                _showStarted = false;
                _isHiding = false;

                _suppressClosing = true;
                try
                {
                    if (_flyout != null)
                        _flyout.Hide();
                    else
                        _popup.Close();
                }
                finally
                {
                    _suppressClosing = false;
                }

                // 若 Closed 事件未触发清理（例如弹层已被外部销毁），这里兜底恢复子控件。
                ResetVisual();
            }
            catch (OperationCanceledException)
            {
                // 被重新打开或外部强制关闭打断。
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "弹层隐藏动画执行失败");
                if (!cts.Token.IsCancellationRequested && ReferenceEquals(_control, control))
                {
                    _isHiding = false;
                    _showStarted = false;
                    _suppressClosing = true;
                    try
                    {
                        if (_flyout != null)
                            _flyout.Hide();
                        else
                            _popup.Close();
                    }
                    finally
                    {
                        _suppressClosing = false;
                    }
                    ResetVisual();
                }
            }
            finally
            {
                if (ReferenceEquals(_animationCts, cts))
                    _animationCts = null;
                cts.Dispose();
            }
        }

        private void OnPopupClosed(object? sender, EventArgs e) => CleanupAfterClose();

        private void OnFlyoutClosed(object? sender, EventArgs e) => CleanupAfterClose();

        private void CleanupAfterClose()
        {
            _presentationVersion++;
            CancelAnimation();
            _isHiding = false;
            _showStarted = false;
            ResetVisual();
        }

        private (double Opacity, Point Offset) CaptureAndCancelAnimation(Control control)
        {
            var opacity = control.Opacity;
            var offset = _translate != null
                ? new Point(_translate.X, _translate.Y)
                : new Point(0, 0);

            CancelAnimation();

            // 取消旧动画会让属性回退到基准值，先把基准值设为当前看到的动画值，
            // 这样新动画可以从中途平滑接续，不会出现闪跳。
            control.Opacity = opacity;
            if (_translate != null)
            {
                _translate.X = offset.X;
                _translate.Y = offset.Y;
            }

            return (opacity, offset);
        }

        private Animation CreateAnimation(
            TimeSpan duration,
            Easing easing,
            (double Opacity, Point Offset) from,
            (double Opacity, Point Offset) to)
        {
            var startFrame = new KeyFrame
            {
                Cue = new Cue(0),
                Setters = { new Setter(Visual.OpacityProperty, from.Opacity) }
            };
            var endFrame = new KeyFrame
            {
                Cue = new Cue(1),
                Setters = { new Setter(Visual.OpacityProperty, to.Opacity) }
            };

            // 原控件通过 TransformOperations 字符串控制变换时没有独立的 TranslateTransform，
            // 此时不能添加位移关键帧，否则对应动画器不会完成，RunAsync 会一直等待。
            if (_translate != null)
            {
                startFrame.Setters.Add(new Setter(TranslateTransform.XProperty, from.Offset.X));
                startFrame.Setters.Add(new Setter(TranslateTransform.YProperty, from.Offset.Y));
                endFrame.Setters.Add(new Setter(TranslateTransform.XProperty, to.Offset.X));
                endFrame.Setters.Add(new Setter(TranslateTransform.YProperty, to.Offset.Y));
            }

            return new Animation
            {
                Duration = duration,
                Easing = easing,
                Children = { startFrame, endFrame }
            };
        }

        private void CancelAnimation()
        {
            _animationCts?.Cancel();
            _animationCts = null;
        }

        private void ResetVisual()
        {
            var control = _control;
            _control = null;
            _translate = null;

            var originalTransform = _originalTransform;
            var originalOpacity = _originalOpacity;
            _originalTransform = null;
            _originalOpacity = 1;

            if (control == null)
                return;

            control.Opacity = originalOpacity;
            control.RenderTransform = originalTransform;
        }
    }
}

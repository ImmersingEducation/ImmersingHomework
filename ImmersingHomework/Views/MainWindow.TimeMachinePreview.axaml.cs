using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using ImmersingHomework.Services;
using ImmersingHomework.Shared.Models;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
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
}

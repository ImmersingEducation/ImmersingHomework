using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using ImmersingHomework.Models;
using ImmersingHomework.Shared.Controls;
using ImmersingHomework.Shared.Models;

namespace ImmersingHomework.Controls;

/// <summary>
/// 主界面内容区的静态导出版本。只负责按主界面的列布局和卡片样式摆放作业，
/// 不包含任何点按交互或滚动容器，测量时高度会随全部作业内容自然增长。
/// </summary>
public partial class HomeworkExportView : UserControl
{
    /// <summary>导出图片中每列（也就是每张作业卡片）的固定宽度。</summary>
    public const double CardWidth = 352;

    /// <summary>导出图片内容区左右外边距。</summary>
    private const double ContentHorizontalMargin = 16;

    /// <summary>导出图片相邻列之间的间距。</summary>
    private const double ColumnSpacing = 32;

    /// <summary>按列数计算导出图片宽度：左右边距 + 固定宽度列 + 列间距。</summary>
    public static double GetImageWidth(int columnCount)
    {
        var columns = Math.Clamp(columnCount, 1, 6);
        return ContentHorizontalMargin * 2
            + CardWidth * columns
            + ColumnSpacing * (columns - 1);
    }

    private IBrush _backgroundBrush = Brushes.White;
    private IBrush _cardBackgroundBrush = Brushes.White;
    private IBrush _primaryTextBrush = Brushes.Black;
    private IBrush _secondaryTextBrush = Brushes.Gray;

    public HomeworkExportView()
    {
        InitializeComponent();
        ApplyThemeResources();
    }

    public void SetHomework(Homework homework)
    {
        SetHomework(homework, AppSettings.Instance.MainViewColumns.Value);
    }

    public void SetHomework(Homework homework, int columnCount)
    {
        ApplyThemeResources();

        var today = DateOnly.FromDateTime(DateTime.Now);
        DateTextBlock.Text = $"{homework.Date.Month}月{homework.Date.Day}日"
            + (homework.Date == today ? " 今天" : string.Empty);
        TitleTextBlock.Text = AppSettings.Instance.MainViewTitleText.Value ?? string.Empty;

        var subjectPanels = BuildSubjectPanels(homework);
        var hasHomework = subjectPanels.Count > 0;

        BuildColumns(subjectPanels, columnCount);
        HomeworkGrid.IsVisible = hasHomework;
        NoHomeworkText.IsVisible = !hasHomework;
    }

    private void ApplyThemeResources()
    {
        _backgroundBrush = FindBrush("ApplicationPageBackgroundThemeBrush", Colors.White);
        _cardBackgroundBrush = FindBrush("CardBackgroundFillColorDefaultBrush", Colors.White);
        _primaryTextBrush = FindBrush("TextFillColorPrimaryBrush", Colors.Black);
        _secondaryTextBrush = FindBrush("TextFillColorSecondaryBrush", Colors.DimGray);

        RootBackground.Background = _backgroundBrush;
        HeaderBackground.Background = _cardBackgroundBrush;
        DateTextBlock.Foreground = _primaryTextBrush;
        TitleTextBlock.Foreground = _primaryTextBrush;
        NoHomeworkText.Foreground = _secondaryTextBrush;
    }

    private static IBrush FindBrush(string resourceKey, Avalonia.Media.Color fallback)
    {
        if (Application.Current is { } app &&
            app.TryFindResource(resourceKey, app.ActualThemeVariant, out var resource) &&
            resource is IBrush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }

    private List<Control> BuildSubjectPanels(Homework homework)
    {
        var panels = new List<Control>();
        if (homework.HomeworkItems is not { Count: > 0 })
            return panels;

        var themeVariant = Application.Current?.ActualThemeVariant ?? ThemeVariant.Light;
        var tagColorMap = AppSettings.Instance.Tags
            .Where(t => !string.IsNullOrEmpty(t.Name))
            .ToDictionary(t => t.Name, t => t.Color.ToAvaloniaColor());

        foreach (var subject in homework.GetSubjectsInOrder())
        {
            if (string.IsNullOrEmpty(subject))
                continue;

            var subjectItems = homework.GetHomeworkItemsBySubject(subject);
            if (subjectItems is not { Count: > 0 })
                continue;

            panels.Add(BuildSubjectPanel(subject, subjectItems, tagColorMap, themeVariant));
        }

        return panels;
    }

    private Control BuildSubjectPanel(
        string subject,
        List<HomeworkItem> items,
        IReadOnlyDictionary<string, Avalonia.Media.Color> tagColorMap,
        ThemeVariant themeVariant)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 16,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        panel.Children.Add(new TextBlock
        {
            Text = subject,
            FontSize = 32,
            FontWeight = FontWeight.Bold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = _primaryTextBrush
        });

        var itemHost = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 12
        };
        panel.Children.Add(itemHost);

        foreach (var item in items)
        {
            if (item is not null)
                itemHost.Children.Add(BuildItemCard(item, tagColorMap, themeVariant));
        }

        return panel;
    }

    private Control BuildItemCard(
        HomeworkItem item,
        IReadOnlyDictionary<string, Avalonia.Media.Color> tagColorMap,
        ThemeVariant themeVariant)
    {
        var card = new Border
        {
            Width = CardWidth,
            MinHeight = 160,
            CornerRadius = new CornerRadius(24),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = _cardBackgroundBrush
        };

        var contentPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(16),
            Spacing = 8
        };
        card.Child = contentPanel;

        contentPanel.Children.Add(new TextBlock
        {
            Text = item.Content,
            FontSize = 24,
            TextWrapping = TextWrapping.Wrap,
            Foreground = _primaryTextBrush
        });

        var tagPanel = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 4
        };
        contentPanel.Children.Add(tagPanel);

        if (item.Tags is not null)
        {
            foreach (var tagModel in item.Tags)
            {
                if (string.IsNullOrEmpty(tagModel.Name))
                    continue;

                var identifier = tagColorMap.TryGetValue(tagModel.Name, out var configuredColor)
                    ? configuredColor
                    : tagModel.Color.ToAvaloniaColor();
                var displayColor = TagColorPalette.Resolve(identifier, themeVariant);
                tagPanel.Children.Add(new Tag
                {
                    TagName = tagModel.Name,
                    // 导出时不依赖控件的 ActualThemeVariant，直接把当前主题下的
                    // 显示颜色传给 Tag，确保离线渲染与主界面配色一致。
                    TagColor = new SolidColorBrush(displayColor),
                    UseThemeVariantColor = false
                });
            }
        }

        return card;
    }

    private void BuildColumns(IReadOnlyList<Control> subjectPanels, int requestedColumnCount)
    {
        HomeworkGrid.Children.Clear();
        HomeworkGrid.ColumnDefinitions.Clear();
        HomeworkGrid.RowDefinitions.Clear();

        var columnCount = Math.Clamp(requestedColumnCount, 1, 6);
        for (var column = 0; column < columnCount; column++)
            HomeworkGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(CardWidth)));

        if (subjectPanels.Count == 0)
            return;

        var columnSizes = GetColumnSizes(subjectPanels.Count, columnCount);
        var subjectIndex = 0;
        for (var column = 0; column < columnCount; column++)
        {
            var columnPanel = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Spacing = 32,
                VerticalAlignment = VerticalAlignment.Top
            };
            Grid.SetColumn(columnPanel, column);
            HomeworkGrid.Children.Add(columnPanel);

            for (var i = 0; i < columnSizes[column] && subjectIndex < subjectPanels.Count; i++)
                columnPanel.Children.Add(subjectPanels[subjectIndex++]);
        }
    }

    private static int[] GetColumnSizes(int subjectCount, int columnCount)
    {
        var sizes = new int[columnCount];
        var baseSize = subjectCount / columnCount;
        var extra = subjectCount % columnCount;
        for (var column = 0; column < columnCount; column++)
            sizes[column] = baseSize + (column < extra ? 1 : 0);

        return sizes;
    }
}

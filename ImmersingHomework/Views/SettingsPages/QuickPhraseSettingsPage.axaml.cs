using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Controls;
using ImmersingHomework.Models;
using Serilog;

namespace ImmersingHomework.Views.SettingsPages;

public partial class QuickPhraseSettingsPage : UserControl
{
    private readonly ILogger _logger = Log.ForContext<QuickPhraseSettingsPage>();
    private readonly SettingsListReorder _reorder;

    public QuickPhraseSettingsPage()
    {
        _logger.Debug("QuickPhraseSettingsPage 初始化");
        InitializeComponent();
        _reorder = new SettingsListReorder(QuickPhrasePanel, ListScrollViewer, MovePhrase);
        this.AttachedToVisualTree += (_, _) =>
        {
            _logger.Debug("QuickPhraseSettingsPage 附加到视觉树，刷新快捷短语列表");
            Refresh();
        };
    }

    public void Refresh()
    {
        var phrases = AppSettings.Instance.HomeworkQuickPhrase;
        _logger.Debug("刷新快捷短语列表，共 {Count} 个短语", phrases.Count);

        _reorder.Cancel();
        QuickPhrasePanel.Children.Clear();
        for (var i = 0; i < phrases.Count; i++)
        {
            var phrase = phrases[i];
            var row = new SettingsListItem
            {
                Title = phrase,
                Description = $"{phrase.Length} 个字符",
                LeadingContent = CreatePhraseBadge(),
                IsReorderable = true,
                ShowSeparator = i < phrases.Count - 1
            };
            row.EditRequested += async (_, _) => await EditPhrase(phrase);
            row.DeleteRequested += async (_, _) => await DeletePhrase(phrase);
            QuickPhrasePanel.Children.Add(row);
        }

        CountText.Text = $"共 {phrases.Count} 个快捷短语";
        EmptyState.IsVisible = phrases.Count == 0;
        ListScrollViewer.IsVisible = phrases.Count > 0;
    }

    private static Control CreatePhraseBadge()
    {
        var badge = new Border();
        badge.Classes.Add("codeBadge");
        badge.Child = new TextBlock { Text = "短" };
        return badge;
    }

    private void MovePhrase(int oldIndex, int newIndex)
    {
        var phrases = AppSettings.Instance.HomeworkQuickPhrase;
        if (oldIndex < 0 || oldIndex >= phrases.Count)
            return;

        newIndex = Math.Clamp(newIndex, 0, phrases.Count - 1);
        if (oldIndex == newIndex)
            return;

        _logger.Information("调整快捷短语顺序: {OldIndex} -> {NewIndex}", oldIndex, newIndex);
        var phrase = phrases[oldIndex];
        phrases.RemoveAt(oldIndex);
        phrases.Insert(newIndex, phrase);
        AppSettings.Instance.NotifyHomeworkQuickPhraseChanged();
        UpdateSeparators();
    }

    private void UpdateSeparators()
    {
        for (var i = 0; i < QuickPhrasePanel.Children.Count; i++)
        {
            if (QuickPhrasePanel.Children[i] is SettingsListItem row)
                row.ShowSeparator = i < QuickPhrasePanel.Children.Count - 1;
        }
    }

    private async void AddPhraseButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _logger.Information("用户点击添加快捷短语按钮");
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window == null)
            return;

        var phrase = await ShowPhraseDialog(window, null);
        if (string.IsNullOrEmpty(phrase))
            return;

        if (PhraseExists(phrase, null))
        {
            _logger.Warning("快捷短语已存在: {Phrase}", phrase);
            return;
        }

        _logger.Information("添加新快捷短语: {Phrase}", phrase);
        AppSettings.Instance.HomeworkQuickPhrase.Add(phrase);
        AppSettings.Instance.NotifyHomeworkQuickPhraseChanged();
        Refresh();
    }

    private async Task EditPhrase(string oldPhrase)
    {
        _logger.Information("准备编辑快捷短语: {Phrase}", oldPhrase);
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window == null)
            return;

        var newPhrase = await ShowPhraseDialog(window, oldPhrase);
        if (string.IsNullOrEmpty(newPhrase) || newPhrase == oldPhrase)
            return;

        var index = AppSettings.Instance.HomeworkQuickPhrase.IndexOf(oldPhrase);
        if (index < 0)
        {
            _logger.Warning("待编辑的快捷短语已不存在: {Phrase}", oldPhrase);
            return;
        }

        _logger.Information("更新快捷短语: {OldPhrase} -> {NewPhrase}", oldPhrase, newPhrase);
        AppSettings.Instance.HomeworkQuickPhrase[index] = newPhrase;
        AppSettings.Instance.NotifyHomeworkQuickPhraseChanged();
        Refresh();
    }

    private async Task DeletePhrase(string phrase)
    {
        _logger.Information("准备删除快捷短语: {Phrase}", phrase);
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window == null)
            return;

        var dialog = new FAContentDialog
        {
            Title = "删除快捷短语",
            Content = $"确定要删除快捷短语「{phrase}」吗？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Close
        };
        dialog.UseDangerPrimaryButton();

        var result = await dialog.ShowAsync(window);
        if (result != FAContentDialogResult.Primary)
        {
            _logger.Debug("用户取消删除快捷短语: {Phrase}", phrase);
            return;
        }

        _logger.Information("用户确认删除快捷短语: {Phrase}", phrase);
        AppSettings.Instance.HomeworkQuickPhrase.Remove(phrase);
        AppSettings.Instance.NotifyHomeworkQuickPhraseChanged();
        Refresh();
    }

    private async Task<string?> ShowPhraseDialog(Window window, string? oldPhrase)
    {
        var isNew = oldPhrase == null;
        var textBox = new TextBox
        {
            PlaceholderText = "请输入快捷短语",
            Text = oldPhrase ?? string.Empty,
            Width = 340,
            MaxLength = 200
        };

        var errorText = new TextBlock
        {
            IsVisible = false,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        errorText.Bind(TextBlock.ForegroundProperty,
            new DynamicResourceExtension("SystemFillColorCriticalBrush"));

        var content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "快捷短语内容" },
                textBox,
                errorText
            }
        };

        var dialog = new FAContentDialog
        {
            Title = isNew ? "添加快捷短语" : "编辑快捷短语",
            Content = content,
            PrimaryButtonText = isNew ? "添加" : "保存",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };

        void Validate()
        {
            var phrase = textBox.Text?.Trim() ?? string.Empty;
            var duplicate = PhraseExists(phrase, oldPhrase);
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(phrase) && !duplicate;
            errorText.IsVisible = !string.IsNullOrWhiteSpace(phrase) && duplicate;
            errorText.Text = "该快捷短语已存在，请输入其他内容。";
        }

        textBox.TextChanged += (_, _) => Validate();
        dialog.Opened += (_, _) =>
        {
            textBox.Focus();
            if (!isNew)
                textBox.SelectAll();
        };
        Validate();

        var result = await dialog.ShowAsync(window);
        if (result != FAContentDialogResult.Primary)
            return null;

        return textBox.Text?.Trim();
    }

    private static bool PhraseExists(string phrase, string? exclude)
    {
        foreach (var item in AppSettings.Instance.HomeworkQuickPhrase)
        {
            if (item == phrase && item != exclude)
                return true;
        }

        return false;
    }
}

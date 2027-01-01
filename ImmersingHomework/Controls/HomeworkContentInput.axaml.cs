using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ImmersingHomework.Models;
using Serilog;

namespace ImmersingHomework.Controls;

public partial class HomeworkContentInput : UserControl
{
    private readonly ILogger _logger = Log.ForContext<HomeworkContentInput>();

    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<HomeworkContentInput, string>(nameof(Text), "");

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public HomeworkContentInput()
    {
        _logger.Debug("HomeworkContentInput 初始化");
        InitializeComponent();
        BuildQuickPhrases();

        AppSettings.Instance.HomeworkQuickPhraseChanged += OnQuickPhraseChanged;
        AttachedToVisualTree += (_, _) => BuildQuickPhrases();

        FreeTextBox.TextChanged += (_, _) => SyncTextProperty();
    }

    private void OnQuickPhraseChanged(object? sender, EventArgs e)
    {
        BuildQuickPhrases();
    }

    private void BuildQuickPhrases()
    {
        QuickPhrasePanel.Children.Clear();

        var phrases = AppSettings.Instance.HomeworkQuickPhrase;
        foreach (var phrase in phrases)
        {
            if (string.IsNullOrWhiteSpace(phrase))
                continue;

            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = phrase,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            button.Classes.Add("quick-phrase-button");
            ToolTip.SetTip(button, phrase);
            button.Click += (_, _) => InsertAtCaret(phrase);
            QuickPhrasePanel.Children.Add(button);
        }

        var isEmpty = QuickPhrasePanel.Children.Count == 0;
        QuickPhraseScrollViewer.IsVisible = !isEmpty;
        QuickPhraseEmptyText.IsVisible = isEmpty;
    }

    private void NumericKey_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string value })
            return;

        if (value == "backspace")
        {
            BackspaceAtCaret();
            return;
        }

        InsertAtCaret(value);
    }

    private void InsertAtCaret(string content)
    {
        if (string.IsNullOrEmpty(content))
            return;

        var current = FreeTextBox.Text ?? string.Empty;
        var start = Math.Clamp(FreeTextBox.SelectionStart, 0, current.Length);
        var end = Math.Clamp(FreeTextBox.SelectionEnd, start, current.Length);

        var updated = string.Concat(current.AsSpan(0, start), content, current.AsSpan(end));
        var caret = start + content.Length;

        FreeTextBox.Text = updated;
        FreeTextBox.Focus();
        FreeTextBox.CaretIndex = caret;
    }

    private void BackspaceAtCaret()
    {
        var current = FreeTextBox.Text ?? string.Empty;
        var start = Math.Clamp(FreeTextBox.SelectionStart, 0, current.Length);
        var end = Math.Clamp(FreeTextBox.SelectionEnd, start, current.Length);

        if (start == end)
        {
            if (start == 0)
                return;

            start--;
        }

        var updated = string.Concat(current.AsSpan(0, start), current.AsSpan(end));
        FreeTextBox.Text = updated;
        FreeTextBox.Focus();
        FreeTextBox.CaretIndex = start;
    }

    private void SyncTextProperty()
    {
        SetValue(TextProperty, FreeTextBox.Text ?? "");
    }

    public string GetContent()
    {
        return FreeTextBox.Text?.Trim() ?? "";
    }

    public void SetHomeworkContent(string content, string? templateName, List<string>? parameters)
    {
        _logger.Debug("设置作业内容, Content: {Content}", content);
        FreeTextBox.Text = content ?? string.Empty;
        SyncTextProperty();
    }

    public string? GetTemplateName() => null;

    public List<string>? GetTemplateParameters() => null;

    public bool HasUnfilledTemplateParameters() => false;
}

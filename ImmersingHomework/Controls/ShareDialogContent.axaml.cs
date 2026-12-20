using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Models;
using ImmersingHomework.Shared.Enums;
using Serilog;

namespace ImmersingHomework.Controls;

public partial class ShareDialogContent : UserControl
{
    private static Bitmap? _clipboardBitmap;

    private FAContentDialog? _dialog;

    public ExportFormat? SelectedFormat { get; private set; }

    public ShareDialogContent()
    {
        InitializeComponent();
    }

    public static async Task<ExportFormat?> ShowFormatDialogAsync(Window owner)
    {
        var content = new ShareDialogContent();
        var dialog = new FAContentDialog
        {
            Title = "选择导出格式",
            Content = content,
            CloseButtonText = "取消"
        };
        content._dialog = dialog;
        dialog.CloseButtonClick += (_, _) => dialog.Hide();
        await dialog.ShowAsync(owner);
        return content.SelectedFormat;
    }

    public static async Task ShowErrorDialogAsync(Window owner, string title, string message)
    {
        var errorDialog = new FAContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "关闭"
        };
        errorDialog.CloseButtonClick += (_, _) => errorDialog.Hide();
        await errorDialog.ShowAsync(owner);
    }

    public static async Task<int?> ShowImageExportColumnDialogAsync(Window owner)
    {
        var defaultColumns = Math.Clamp(AppSettings.Instance.MainViewColumns.Value, 1, 6);
        var columnInput = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 6,
            Increment = 1,
            Value = defaultColumns,
            FormatString = "0",
            ClipValueToMinMax = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(new TextBlock { Text = "请选择导出图片的列数（1~6 列）：" });
        panel.Children.Add(columnInput);

        int? selectedColumns = null;
        var dialog = new FAContentDialog
        {
            Title = "选择导出列数",
            Content = panel,
            PrimaryButtonText = "导出",
            CloseButtonText = "取消"
        };
        dialog.PrimaryButtonClick += (_, _) =>
        {
            var value = columnInput.Value ?? defaultColumns;
            selectedColumns = Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 1, 6);
            dialog.Hide();
        };
        dialog.CloseButtonClick += (_, _) => dialog.Hide();
        await dialog.ShowAsync(owner);
        return selectedColumns;
    }

    public static async Task ShowExportResultDialogAsync(
        Window owner,
        string outputPath,
        bool isImage,
        ILogger logger,
        Action<string, string?, TimeSpan?> showError)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var dialog = new FAContentDialog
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
                logger.Error(ex, "打开文件失败: {Path}", fullPath);
                showError("打开文件失败", ex.Message, TimeSpan.Zero);
            }
            dialog.Hide();
        };
        if (isImage)
        {
            dialog.SecondaryButtonClick += async (_, _) =>
            {
                var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard;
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
                var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard;
                if (clipboard is not null)
                {
                    await clipboard.SetTextAsync(fullPath);
                }
                dialog.Hide();
            };
        }
        dialog.CloseButtonClick += (_, _) => { dialog.Hide(); };
        await dialog.ShowAsync(owner);
    }

    public static async Task ShowQrCodeDialogAsync(Window owner, string qrCodePath)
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
        var dialog = new FAContentDialog
        {
            Title = "二维码导出",
            Content = image,
            PrimaryButtonText = "复制",
            CloseButtonText = "关闭"
        };
        dialog.PrimaryButtonClick += async (_, _) =>
        {
            var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetBitmapAsync(qrBitmap);
                await clipboard.FlushAsync();
            }
            dialog.Hide();
        };
        dialog.CloseButtonClick += (_, _) => { dialog.Hide(); };
        await dialog.ShowAsync(owner);
    }

    private void ImageButton_OnClick(object? sender, RoutedEventArgs e) => SelectFormat(ExportFormat.Image);

    private void PdfButton_OnClick(object? sender, RoutedEventArgs e) => SelectFormat(ExportFormat.Pdf);

    private void QrCodeButton_OnClick(object? sender, RoutedEventArgs e) => SelectFormat(ExportFormat.QrCode);

    private void SelectFormat(ExportFormat format)
    {
        SelectedFormat = format;
        _dialog?.Hide();
    }
}

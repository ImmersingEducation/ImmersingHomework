using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using FluentAvalonia.UI.Controls;
using ImmersingHomework.Controls;
using ImmersingHomework.Models;
using ImmersingHomework.Services;
using ImmersingHomework.Shared.Enums;
using ImmersingHomework.Shared.Services;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
    private Bitmap? _clipboardBitmap;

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
                var columnCount = await ShowImageExportColumnDialogAsync();
                if (columnCount is null) return;

                var outputPath = $"Outputs/{Date:yyyy-MM-dd}_{DateTime.Now:HH-mm-ss}.png";
                var exportView = new HomeworkExportView();
                exportView.SetHomework(homework, columnCount.Value);
                var exportWidth = HomeworkExportView.GetImageWidth(columnCount.Value);
                HomeworkImageService.SaveControlImage(exportView, exportWidth, outputPath);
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

    private async Task<int?> ShowImageExportColumnDialogAsync()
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
        var panel = new StackPanel { Spacing = 8, Margin = new Avalonia.Thickness(0, 8, 0, 0) };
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
        await dialog.ShowAsync(this);
        return selectedColumns;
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
}

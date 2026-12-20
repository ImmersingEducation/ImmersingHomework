using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ImmersingHomework.Controls;
using ImmersingHomework.Services;
using ImmersingHomework.Shared.Enums;
using ImmersingHomework.Shared.Services;

namespace ImmersingHomework.Views;

public partial class MainWindow : Window
{
    private async void ShareButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var homework = _storageService.Load(Date);
        if (homework is null) return;

        var exportFormat = await ShareDialogContent.ShowFormatDialogAsync(this);
        if (exportFormat is null) return;

        try
        {
            if (exportFormat == ExportFormat.Image)
            {
                var columnCount = await ShareDialogContent.ShowImageExportColumnDialogAsync(this);
                if (columnCount is null) return;

                var outputPath = $"Outputs/{Date:yyyy-MM-dd}_{DateTime.Now:HH-mm-ss}.png";
                var exportView = new HomeworkExportView();
                exportView.SetHomework(homework, columnCount.Value);
                var exportWidth = HomeworkExportView.GetImageWidth(columnCount.Value);
                HomeworkImageService.SaveControlImage(exportView, exportWidth, outputPath);
                ShowSuccess("图片已导出", Path.GetFullPath(outputPath));
                await ShareDialogContent.ShowExportResultDialogAsync(
                    this,
                    outputPath,
                    isImage: true,
                    _logger,
                    (title, message, duration) => ShowError(title, message, duration));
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
                await ShareDialogContent.ShowExportResultDialogAsync(
                    this,
                    outputPath,
                    isImage: false,
                    _logger,
                    (title, message, duration) => ShowError(title, message, duration));
            }
            else if (exportFormat == ExportFormat.QrCode)
            {
                var outputPath = $"Outputs/{Date:yyyy-MM-dd}_{DateTime.Now:HH-mm-ss}.png";
                var qrOutputPath = HomeworkQrCodeService.GenerateQrCode(homework, outputPath);
                if (qrOutputPath is null)
                {
                    ShowError("二维码导出失败", "作业数据量过大，超出了二维码的存储上限，请尝试减少作业条目数量。",
                        TimeSpan.Zero);
                    await ShareDialogContent.ShowErrorDialogAsync(this, "二维码导出失败",
                        "作业数据量过大，超出了二维码的存储上限，请尝试减少作业条目数量。");
                }
                else
                {
                    ShowSuccess("二维码已导出", Path.GetFullPath(qrOutputPath));
                    await ShareDialogContent.ShowQrCodeDialogAsync(this, qrOutputPath);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出作业失败，格式: {Format}", exportFormat);
            ShowError("导出失败", ex.Message, TimeSpan.Zero);
        }
    }
}

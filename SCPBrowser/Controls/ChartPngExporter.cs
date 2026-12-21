using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SCPBrowser.Services;

namespace SCPBrowser.Controls;

public static class ChartPngExporter
{
    internal const int DefaultDpi = 300;
    private const double Margin = 16;

    /// <summary>Renders the laid-out chart with a white margin, without reparenting or resizing it.</summary>
    public static BitmapSource Render(FrameworkElement chart, double dpi = DefaultDpi)
    {
        var chartSize = new Size(chart.ActualWidth, chart.ActualHeight);
        if (chartSize.Width <= 0 || chartSize.Height <= 0)
            throw new InvalidOperationException("The chart must be laid out before it can be saved.");

        double pixelsPerDip = dpi / 96;
        int width = (int)Math.Ceiling((chartSize.Width + 2 * Margin) * pixelsPerDip);
        int height = (int)Math.Ceiling((chartSize.Height + 2 * Margin) * pixelsPerDip);
        var area = new Size(width / pixelsPerDip, height / pixelsPerDip);
        var offset = VisualTreeHelper.GetOffset(chart);
        var chartBrush = new VisualBrush(chart)
        {
            AutoLayoutContent = false,
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(offset.X, offset.Y, chartSize.Width, chartSize.Height),
        };
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(area));
            context.DrawRectangle(chartBrush, null, new Rect(new Point(Margin, Margin), chartSize));
        }

        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        chartBrush.Visual = null;
        bitmap.Freeze();
        return bitmap;
    }

    public static string SuggestedPath(string inputPath, string slug) =>
        Path.Combine(Path.GetDirectoryName(inputPath) ?? string.Empty, $"{Path.GetFileNameWithoutExtension(inputPath)}_{slug}.png");

    public static void Save(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    public static SaveFileDialog CreateSaveDialog(string suggestedPath, string title) =>
        new()
        {
            FileName = Path.GetFileName(suggestedPath),
            InitialDirectory = Path.GetDirectoryName(suggestedPath) ?? string.Empty,
            Filter = "PNG image|*.png",
            DefaultExt = ".png",
            AddExtension = true,
            Title = title,
        };

    public static void SaveWithDialog(FrameworkElement owner, bool hasData, string suggestedPath, string title,
        Action<string> save)
    {
        if (!hasData)
            return;

        var dialog = CreateSaveDialog(suggestedPath, title);
        if (!FilePicker.Show(dialog, Window.GetWindow(owner)))
            return;

        try
        {
            save(dialog.FileName);
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Could not save the image:\n\n{ex.Message}", "Save Plot", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}

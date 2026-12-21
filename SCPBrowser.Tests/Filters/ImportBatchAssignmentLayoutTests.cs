using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

public sealed class ImportBatchAssignmentLayoutTests
{
    [Fact]
    public async Task BothApplyToFilteredLabelsFitAtTheDefaultDialogSize()
    {
        string folder = TestData.NewScratchFolder("import-batch-layout");
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Import layout", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        try
        {
            await Sta.RunAsync(async () =>
            {
                var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder)
                {
                    ShowMessage = (message, caption, _, _) => throw new InvalidOperationException($"{caption}: {message}"),
                };
                try
                {
                    await dialog.Loading;
                    var root = (FrameworkElement)dialog.Content;
                    await Renders.SaveAsync(root, "import-batch-assignment", dialog.Width, dialog.Height);

                    var batch = Assert.IsType<Grid>(dialog.FindName("BatchAssignmentControls"));
                    var buttons = batch.Children.OfType<Button>()
                        .Where(button => button.Content is string text && text.EndsWith("Apply to Filtered", StringComparison.Ordinal))
                        .ToArray();
                    Assert.Equal(2, buttons.Length);
                    Assert.All(buttons, AssertLabelFits);
                }
                finally
                {
                    dialog.Close();
                }
            });
        }
        finally
        {
            SqlitePools.Release(project);
        }
    }

    private static void AssertLabelFits(Button button)
    {
        var border = Assert.IsType<Border>(VisualTreeHelper.GetChild(button, 0));
        var presenter = Assert.IsType<ContentPresenter>(border.Child);
        var label = Assert.IsType<TextBlock>(VisualTreeHelper.GetChild(presenter, 0));
        var unbounded = new TextBlock
        {
            Text = label.Text,
            FontFamily = label.FontFamily,
            FontSize = label.FontSize,
            FontWeight = label.FontWeight,
            FontStyle = label.FontStyle,
        };
        unbounded.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double slotHeight = LayoutInformation.GetLayoutSlot(presenter).Height;
        Assert.True(slotHeight >= unbounded.DesiredSize.Height,
            $"Label '{label.Text}' needs {unbounded.DesiredSize.Height:0.##} DIPs and has {slotHeight:0.##} DIPs.");
    }
}

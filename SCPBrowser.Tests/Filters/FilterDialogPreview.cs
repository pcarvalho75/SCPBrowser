using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Models;

namespace SCPBrowser.Tests.Filters;

internal static class FilterDialogPreview
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task PickAsync(ImportParquetDialog dialog, string report, bool selectPlateAfterRead = false)
    {
        await dialog.Loading;
        var plates = Assert.IsType<ComboBox>(dialog.FindName("PlateComboBox"));
        var plate = Assert.Single(dialog.Plates);
        Assert.Same(dialog.Plates, plates.ItemsSource);
        Assert.Same(plate, dialog.SelectedPlate);
        if (selectPlateAfterRead)
        {
            plates.SelectedItem = null;
            typeof(ImportParquetDialog).GetField("_afterPreviewParsedForTest", Private)!.SetValue(dialog, new Func<string, Task>(_ =>
            {
                Assert.False(Assert.IsType<Button>(dialog.FindName("ImportButton")).IsEnabled);
                plates.SelectedItem = plate;
                return Task.CompletedTask;
            }));
        }
        else
        {
            plates.SelectedItem = plate;
        }

        var pick = typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!;
        await (Task)pick.Invoke(dialog, [report])!; // returns after the selected preview is published
        Assert.NotEmpty(dialog.RawFiles);
        Assert.All(dialog.RawFiles, run => Assert.Equal(plate.PlateId, run.PlateId));
    }
}

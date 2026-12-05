using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>Clearing the cell-type labels leaves the Explorer in a state from which the cells can be classified again.</summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ClearClassificationsTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("clearlabels");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string ModeOf(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    [DataFact]
    public async Task AfterClearChoosingCellTypeClassifiesTheCellsAgain()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        await ProjectWindow.WriteGroundTruth2ReferenceAsync(_folder, project);

        long storedAtOpen = 0, storedAfterClear = -1, storedAfterChoosing = 0;
        string? message = null;
        bool cellTypeChoosableAfterClear = false;
        string modeAtOpen = "", modeAfterClear = "", modeAfterChoosing = "";

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                var combo = ProjectWindow.Field<ComboBox>(explorer, "ColorModeComboBox");
                var cellTypeItem = ProjectWindow.Field<ComboBoxItem>(explorer, "ColorByCellTypeItem");
                storedAtOpen = ProjectWindow.StoredLabelCount(project);
                modeAtOpen = ModeOf(combo);

                MethodInfo clear = typeof(MainWindow).GetMethod("ClearCellTypeClassificationsAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                message = await (Task<string?>)clear.Invoke(window, null)!;
                storedAfterClear = ProjectWindow.StoredLabelCount(project);
                cellTypeChoosableAfterClear = cellTypeItem.IsEnabled;
                modeAfterClear = ModeOf(combo);

                // What the user does next: pick Cell Type in the Color by list.
                combo.SelectedItem = cellTypeItem;
                var limit = System.Diagnostics.Stopwatch.StartNew();
                while (ProjectWindow.StoredLabelCount(project) == 0 && limit.Elapsed < TimeSpan.FromSeconds(60))
                    await Task.Delay(50);
                await Task.Delay(200);
                storedAfterChoosing = ProjectWindow.StoredLabelCount(project);
                modeAfterChoosing = ModeOf(combo);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(storedAtOpen > 0, "The project opened with no stored labels, so there was nothing to clear.");
        Assert.Equal("CellType", modeAtOpen);
        Assert.NotNull(message);
        Assert.Equal(0, storedAfterClear);

        Assert.True(cellTypeChoosableAfterClear, "With a reference loaded, Cell Type was greyed out after Clear.");
        Assert.NotEqual("CellType", modeAfterClear);

        Assert.Equal(storedAtOpen, storedAfterChoosing);
        Assert.Equal("CellType", modeAfterChoosing);
    }
}

using SCPBrowser.Tests.Load;
using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Services;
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

    /// <summary>
    /// The menu item as a user meets it: the confirmation (answered Yes) must say what then happens, and it does. With a
    /// reference loaded: Cell Type stays choosable, the Color by list leaves Cell Type, choosing Cell Type classifies the
    /// cells again, and so does reopening the project.
    /// </summary>
    [DataFact]
    public async Task ClearLeavesTheExplorerUsableAndTheConfirmationSaysWhatFollows()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        await ProjectWindow.WriteGroundTruth2ReferenceAsync(_folder, project);
        await LoadProject.ClassifyAsImportedAsync(project, Classification.GroundTruth2.Data);

        long storedAtOpen = 0, storedAfterClear = -1, storedAfterChoosing = 0, storedAfterSecondClear = -1, storedAfterReopen = 0;
        bool cellTypeChoosableAfterClear = false;
        string modeAtOpen = "", modeAfterClear = "", modeAfterChoosing = "";
        MethodInfo clickClear = typeof(MainWindow).GetMethod("ClearCellTypeClassifications_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;
        AppMessageBox.ClearRecorded();

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                var combo = ProjectWindow.Field<ComboBox>(explorer, "ColorModeComboBox");
                var cellTypeItem = ProjectWindow.Field<ComboBoxItem>(explorer, "ColorByCellTypeItem");
                storedAtOpen = ProjectWindow.StoredLabelCount(project);
                modeAtOpen = ModeOf(combo);

                // Utils > Clear Cell Type Classifications.
                clickClear.Invoke(window, [window, new System.Windows.RoutedEventArgs()]);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                storedAfterClear = ProjectWindow.StoredLabelCount(project);
                cellTypeChoosableAfterClear = cellTypeItem.IsEnabled;
                modeAfterClear = ModeOf(combo);

                // What the confirmation says first: pick Cell Type in the Color by list.
                combo.SelectedItem = cellTypeItem;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                storedAfterChoosing = ProjectWindow.StoredLabelCount(project);
                modeAfterChoosing = ModeOf(combo);

                // And what it says second: clear again, then open the project again.
                clickClear.Invoke(window, [window, new System.Windows.RoutedEventArgs()]);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                storedAfterSecondClear = ProjectWindow.StoredLabelCount(project);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                storedAfterReopen = ProjectWindow.StoredLabelCount(project);
            }
            finally
            {
                window.Close();
            }
        });

        var cleared = AppMessageBox.RecordedMessages.Where(m => m.Caption == "Clear Classifications").ToList();
        Assert.Equal(4, cleared.Count);   // confirmation and result, twice
        AppMessage confirmation = cleared[0];
        Assert.Equal(System.Windows.MessageBoxImage.Question, confirmation.Icon);
        Assert.Equal(System.Windows.MessageBoxResult.Yes, confirmation.Answer);
        Assert.Contains("when you choose Cell Type in the Explorer's Color by list", confirmation.Text);
        Assert.Contains("press Reclassify All Cells", confirmation.Text);
        Assert.DoesNotContain("automatically", confirmation.Text + cleared[1].Text);

        Assert.True(storedAtOpen > 0, "The project opened with no stored labels, so there was nothing to clear.");
        Assert.Equal("CellType", modeAtOpen);
        Assert.Equal(0, storedAfterClear);
        Assert.True(cellTypeChoosableAfterClear, "With a reference loaded, Cell Type was greyed out after Clear.");
        Assert.NotEqual("CellType", modeAfterClear);

        Assert.Equal(storedAtOpen, storedAfterChoosing);
        Assert.Equal("CellType", modeAfterChoosing);

        Assert.Equal(0, storedAfterSecondClear);
        Assert.Equal(0, storedAfterReopen);   // an open makes no call
    }
}

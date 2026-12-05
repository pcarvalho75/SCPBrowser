using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A project reopens on the view and colour mode it was saved with; the Explorer turns to Cell Type by itself only in a
/// project that saved no colour mode.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class SavedViewTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("savedview");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string TagOf(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    /// <summary>
    /// Opens the project in a new window, waits until the Explorer has drawn, and returns the view and colour mode it
    /// shows; then closes the window and returns the two values the project holds afterwards.
    /// </summary>
    private static async Task<(string View, string Colour, string? StoredView, string? StoredColour)> OpenAsync(string project)
    {
        string view = "", colour = "";
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Show();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var explorer = LoadProject.Field<PeptideTicControl>(window, "PeptideTicTab");
                await explorer.WhenChartIdleAsync();
                view = TagOf(LoadProject.Field<ComboBox>(explorer, "ViewModeComboBox"));
                colour = TagOf(LoadProject.Field<ComboBox>(explorer, "ColorModeComboBox"));
            }
            finally
            {
                window.Close();
            }
        });
        // A change of either list writes it to the project without being awaited; let such a write land.
        await Task.Delay(300);
        SqliteConnection.ClearAllPools();
        var db = new ProjectDatabaseService(project);
        return (view, colour, await db.GetSettingAsync("ViewMode"), await db.GetSettingAsync("ColorMode"));
    }

    [Fact]
    public async Task AProjectSavedOnUmapColouredByKMeansReopensOnUmapColouredByKMeans()
    {
        // The project has a reference, so its cells are classified at open, which used to turn the Explorer to Cell Type.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        var db = new ProjectDatabaseService(project);
        await db.SetSettingAsync("ViewMode", "UMAP");
        await db.SetSettingAsync("ColorMode", "KMeans");
        SqliteConnection.ClearAllPools();

        var first = await OpenAsync(project);
        var second = await OpenAsync(project);

        Assert.Equal(("UMAP", "KMeans"), (first.View, first.Colour));
        Assert.Equal(("UMAP", "KMeans"), (first.StoredView, first.StoredColour));
        Assert.Equal(("UMAP", "KMeans"), (second.View, second.Colour));
    }

    [Fact]
    public async Task AProjectThatSavedNoColourModeOpensOnCellTypeOnceItsCellsAreClassified()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);

        var opened = await OpenAsync(project);

        Assert.Equal("CellType", opened.Colour);
    }
}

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
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                await explorer.WhenChartIdleAsync();
                view = TagOf(ProjectWindow.Field<ComboBox>(explorer, "ViewModeComboBox"));
                colour = TagOf(ProjectWindow.Field<ComboBox>(explorer, "ColorModeComboBox"));
            }
            finally
            {
                window.Close();
                // A change of either list writes it to the project from the window thread without being awaited; once
                // that thread has run everything queued on it, such a write has landed.
                await System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(static () => { },
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        });
        SqlitePools.Release(project);
        var db = new ProjectDatabaseService(project);
        return (view, colour, await db.GetSettingAsync("ViewMode"), await db.GetSettingAsync("ColorMode"));
    }

    /// <summary>
    /// A project with a reference (so its cells are classified at open, which turns the Explorer to Cell Type when no
    /// colour mode is saved) and the given saved view and colour mode, each absent when null, opens twice. Both opens
    /// show the expected view and colour, and a saved key still holds its value after each open.
    /// </summary>
    [Theory]
    [InlineData("UMAP", "KMeans", "UMAP", "KMeans")]
    [InlineData("UMAP", null, "UMAP", "CellType")]
    [InlineData(null, "KMeans", "PeptideTic", "KMeans")]
    [InlineData(null, null, "PeptideTic", "CellType")]
    public async Task AProjectReopensOnItsSavedViewAndColourModeEveryTime(
        string? savedView, string? savedColour, string expectedView, string expectedColour)
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        var db = new ProjectDatabaseService(project);
        // The wait after each open rests on this: a settings write runs to its end on the calling thread (the SQLite
        // provider's asynchronous calls complete synchronously), so once the window thread is idle every write it
        // started has landed. If that ever changes, this fails, and the wait has to change with it.
        Task write = db.SetSettingAsync("SavedViewTestWrite", "1");
        Assert.True(write.IsCompleted, "A settings write no longer completes on the calling thread.");
        await write;
        if (savedView != null) await db.SetSettingAsync("ViewMode", savedView);
        if (savedColour != null) await db.SetSettingAsync("ColorMode", savedColour);
        SqlitePools.Release(project);

        var first = await OpenAsync(project);
        var second = await OpenAsync(project);

        Assert.Equal((expectedView, expectedColour), (first.View, first.Colour));
        Assert.Equal((expectedView, expectedColour), (second.View, second.Colour));
        // Opening writes neither: a saved key keeps its value, and a key never saved stays unsaved (a project with no
        // saved colour mode is shown in Cell Type without that choice being written).
        foreach (var opened in new[] { first, second })
        {
            Assert.Equal(savedView, opened.StoredView);
            Assert.Equal(savedColour, opened.StoredColour);
        }
    }
}

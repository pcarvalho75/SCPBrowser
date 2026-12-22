using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// Reviewing cells in the Cell Plate Viewer is safe: a cell whose image cannot be read shows no picture of another cell and
/// says so, a key typed in an open list records no decision, a note goes to the cell it was typed for, the buttons are off
/// while the run selected is not the one shown, and the arrow keys go on from a cell the filter has just hidden. The viewer
/// is built, never shown.
/// </summary>
public sealed class CellViewerSafetyTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("cellviewersafety");
    private string ProjectPath => Path.Combine(_folder, "project.db");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static byte[] Png(byte grey)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(8, 8, 96, 96, PixelFormats.Gray8, null, Enumerable.Repeat(grey, 64).ToArray(), 8)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private string Read(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString() ?? "";
    }

    /// <summary>Run 1 with six cells, each with a brightfield image and a feature; run 2 with two cells. Zones at 100 and 200.</summary>
    private async Task<CellPlateViewerControl> ViewerAsync()
    {
        var database = new ProjectDatabaseService(ProjectPath);
        await database.CreateProjectAsync("cells", "");
        var plates = new PlateService(ProjectPath);
        int plate1 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int plate2 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        await database.EnsureCellenOneTablesExistAsync();
        Execute($@"INSERT INTO cellenone_runs (cellenone_run_id, plate_id, ejection_bound) VALUES (1, {plate1}, 100), (2, {plate2}, 200);
            INSERT INTO isolated_cells (cell_id, cellenone_run_id, plate_id, drop_no, target_well)
                VALUES (1, 1, {plate1}, 1, 'A1'), (2, 1, {plate1}, 2, 'A2'), (3, 1, {plate1}, 3, 'A3'), (4, 1, {plate1}, 4, 'A4'), (5, 1, {plate1}, 5, 'A5'), (6, 1, {plate1}, 6, 'A6'),
                       (7, 2, {plate2}, 1, 'B1'), (8, 2, {plate2}, 2, 'B2');");
        foreach (int cell in Enumerable.Range(1, 8))
        {
            Execute("INSERT INTO cell_images (cell_id, channel, image_blob, thumb_blob) VALUES (@c, 'Trans', @i, @i)", ("@c", cell), ("@i", Png((byte)(20 * cell))));
            Execute("INSERT INTO cell_features (cell_id, feature, value) VALUES (@c, 'Area', @v)", ("@c", cell), ("@v", 100.0 * cell));
        }
        var viewer = new CellPlateViewerControl();
        viewer.Measure(new Size(1200, 800));
        viewer.Arrange(new Rect(0, 0, 1200, 800));
        await viewer.Initialize(ProjectPath);
        await ChooseRunAsync(viewer, 1);
        return viewer;
    }

    private static List<IsolatedCell> Cells(CellPlateViewerControl viewer) =>
        ((List<IsolatedCell>)typeof(CellPlateViewerControl).GetField("_cells", Private)!.GetValue(viewer)!).OrderBy(c => c.DropNo).ToList();

    private static int? Selected(CellPlateViewerControl viewer) =>
        ((IsolatedCell?)typeof(CellPlateViewerControl).GetField("_selected", Private)!.GetValue(viewer))?.DropNo;

    private static Task CallAsync(CellPlateViewerControl viewer, string method, params object?[] arguments) =>
        (Task)typeof(CellPlateViewerControl).GetMethod(method, Private)!.Invoke(viewer, arguments)!;

    private static async Task ChooseRunAsync(CellPlateViewerControl viewer, int run)
    {
        var runs = (ComboBox)viewer.FindName("RunCombo");
        runs.SelectedItem = ((IEnumerable<CellRunSummary>)runs.ItemsSource).Single(r => r.CellenOneRunId == run);
        await (Task)typeof(CellPlateViewerControl).GetField("_runLoad", Private)!.GetValue(viewer)!;
    }

    private static string Text(CellPlateViewerControl viewer, string name) => ((TextBlock)viewer.FindName(name)).Text;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACellWhoseImageCannotBeReadShowsNoOtherCellsPicture(bool damagedImage)
    {
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerAsync();
            await CallAsync(viewer, "SelectCellAsync", Cells(viewer)[0]);
            var picture = (Image)viewer.FindName("TransImage");
            Assert.NotNull(picture.Source);
            Assert.Contains("Area", Text(viewer, "PhenotypeText"));

            if (damagedImage)
                Execute("UPDATE cell_images SET image_blob = @i WHERE cell_id = 2", ("@i", new byte[] { 1, 2, 3 }));
            else
                Execute("DROP TABLE cell_images; DROP TABLE cell_features;");
            await CallAsync(viewer, "SelectCellAsync", Cells(viewer)[1]);

            Assert.Contains("Drop #:      2", Text(viewer, "DetailText"));
            Assert.Null(picture.Source);
            Assert.DoesNotContain(" 100", Text(viewer, "PhenotypeText"));
            var problem = viewer.FindName("ImageProblemText") as TextBlock;
            Assert.NotNull(problem);
            Assert.Contains("brightfield image of this cell could not be read", problem!.Text);
            Assert.Equal(Visibility.Visible, problem.Visibility);
            viewer.UpdateLayout();
            Renders.Save(viewer, "cellviewer_unreadable_image_" + (damagedImage ? "one" : "all"), 1200, 800);
            if (damagedImage)
            {
                Assert.Contains("200", Text(viewer, "PhenotypeText"));   // its own features are still shown
                await CallAsync(viewer, "SelectCellAsync", Cells(viewer)[2]);
                Assert.NotNull(picture.Source);
                Assert.Equal(Visibility.Collapsed, problem.Visibility);
            }
        });
    }

    [Theory]
    [InlineData(Key.D)]
    [InlineData(Key.Down)]
    public async Task AKeyTypedInAnOpenListIsTheLists(Key key)
    {
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerAsync();
            await CallAsync(viewer, "SelectCellAsync", Cells(viewer)[0]);
            using var host = new HiddenHost(viewer, 1200, 800, 1.0);
            bool Press(object from)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(viewer), Environment.TickCount, key)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = from,
                };
                typeof(CellPlateViewerControl).GetMethod("OnPreviewKeyDown", Private, [typeof(object), typeof(KeyEventArgs)])!.Invoke(viewer, [viewer, args]);
                return args.Handled;
            }

            Assert.False(Press(((ComboBox)viewer.FindName("ReviewFilterCombo")).Items[3]!), "the viewer took the key of an open list");
            Assert.True(Press(viewer), "the viewer no longer takes its own keys");
        });
        // The one decision is the key pressed on the viewer itself.
        Assert.Equal(key == Key.D ? "1" : "0", Read("SELECT COUNT(*) FROM isolated_cells WHERE review_status IS NOT NULL"));
    }

    [Fact]
    public async Task ANoteGoesToTheCellItWasTypedFor()
    {
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerAsync();
            using var host = new HiddenHost(viewer, 1200, 800, 1.0);
            var box = (TextBox)viewer.FindName("ReviewNoteBox");
            await CallAsync(viewer, "SelectCellAsync", Cells(viewer)[0]);
            box.Text = "two nuclei";
            // The window is not the active one, so no keyboard focus moves here: when the viewer takes the focus, as it does
            // for every selection, the box is told that it lost it, as the keyboard would tell it.
            FocusManager.SetFocusedElement(FocusManager.GetFocusScope(viewer), null);
            viewer.GotFocus += (_, _) => box.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, box, viewer)
            {
                RoutedEvent = Keyboard.LostKeyboardFocusEvent,
            });
            await CallAsync(viewer, "SelectCellAsync", Cells(viewer)[1]);
            Assert.Equal("", box.Text);
        });
        Assert.Equal("two nuclei", Read("SELECT group_concat(review_note, '|') FROM isolated_cells WHERE cell_id = 1"));
        Assert.Equal("", Read("SELECT group_concat(review_note, '|') FROM isolated_cells WHERE cell_id <> 1"));
    }

    [Fact]
    public async Task ARunThatCannotBeReadIsShownEmptyWithItsButtonsOff()
    {
        string[] buttons = ["SaveBoundsButton", "ReanalyzeButton", "ReconcileButton", "ApplyDiscardsButton"];
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerAsync();
            Execute("UPDATE isolated_cells SET review_status = 'discard' WHERE cell_id = 1");
            await ChooseRunAsync(viewer, 2);
            await ChooseRunAsync(viewer, 1);
            Assert.Equal(6, Cells(viewer).Count);
            Assert.True(((Button)viewer.FindName("SaveBoundsButton")).IsEnabled);

            bool whileReading = true;
            typeof(CellPlateViewerControl).GetField("_beforeRunReadForTest", Private)!.SetValue(viewer, new Func<Task>(() =>
            {
                whileReading = buttons.Any(name => ((Button)viewer.FindName(name)).IsEnabled);
                throw new IOException("the disk is away");
            }));
            await ChooseRunAsync(viewer, 2);

            Assert.False(whileReading, "a button acted on the new run while the old one was on screen");
            Assert.Empty(Cells(viewer));
            Assert.Null(((Xceed.Wpf.Toolkit.IntegerUpDown)viewer.FindName("EjBoundBox")).Value);
            Assert.All(buttons, name => Assert.False(((Button)viewer.FindName(name)).IsEnabled, name));
            Assert.Contains("\"Plate 2\" could not be read", Text(viewer, "InfoText"));
            Assert.Contains("the disk is away", Text(viewer, "InfoText"));

            typeof(CellPlateViewerControl).GetField("_beforeRunReadForTest", Private)!.SetValue(viewer, null);
            await ChooseRunAsync(viewer, 1);
            Assert.Equal(6, Cells(viewer).Count);
            Assert.True(((Button)viewer.FindName("SaveBoundsButton")).IsEnabled);
        });
        Assert.Equal("200", Read("SELECT ejection_bound FROM cellenone_runs WHERE cellenone_run_id = 2"));
    }

    [Fact]
    public async Task OneDamagedThumbnailLeavesTheOtherCellsShown()
    {
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerAsync();
            Execute("UPDATE cell_images SET thumb_blob = @i WHERE cell_id = 3", ("@i", new byte[] { 9, 9, 9 }));
            await ChooseRunAsync(viewer, 2);
            await ChooseRunAsync(viewer, 1);

            var tiles = ((Canvas)viewer.FindName("GridCanvas")).Children.OfType<Border>().ToList();
            Assert.Equal(6, tiles.Count);
            Assert.Contains("1 image could not be read", Text(viewer, "InfoText"));
            Assert.Contains("could not be read", (string)tiles.Single(t => ((IsolatedCell)t.Tag).DropNo == 3).ToolTip);
        });
    }

    [Fact]
    public async Task AfterADecisionTheArrowsGoOnFromTheCellTheFilterHid()
    {
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerAsync();
            Execute("UPDATE isolated_cells SET review_status = 'flag' WHERE cellenone_run_id = 1");
            await ChooseRunAsync(viewer, 2);
            await ChooseRunAsync(viewer, 1);
            using var host = new HiddenHost(viewer, 1200, 800, 1.0);
            var filter = (ComboBox)viewer.FindName("ReviewFilterCombo");
            filter.SelectedIndex = 1;   // Needs review
            await CallAsync(viewer, "SelectCellAsync", Cells(viewer)[2]);

            await CallAsync(viewer, "SetSelectedReviewAsync", "keep");   // hides cell 3
            await CallAsync(viewer, "MoveSelectionAsync", 1, 0);
            Assert.Equal(4, Selected(viewer));
            await CallAsync(viewer, "SetSelectedReviewAsync", "keep");
            await CallAsync(viewer, "MoveSelectionAsync", -1, 0);
            Assert.Equal(2, Selected(viewer));
            await CallAsync(viewer, "SelectCellAsync", Cells(viewer)[5]);
            await CallAsync(viewer, "SetSelectedReviewAsync", "keep");
            await CallAsync(viewer, "MoveSelectionAsync", 1, 0);         // none after it: the last one still shown
            Assert.Equal(5, Selected(viewer));
        });
    }
}

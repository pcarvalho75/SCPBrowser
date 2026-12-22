using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using static SCPBrowser.Tests.Infrastructure.CellenOneRunFolder;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The image check of a cellenONE run says what it did, at the import and at Reanalyze alike: a cell whose image cannot be
/// read is skipped and named, a run that cannot be checked is reported as not checked (never as 0 doublets), a check that
/// fails is a warning of the import, and the plate tells a cell that was not checked from one that holds one cell.
/// </summary>
public sealed class CellImageAnalysisTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly ScratchFolder _scratch = TestData.Scratch("cellimages");

    public void Dispose() => _scratch.Dispose();

    /// <summary>Imports a run of these images; returns the project and what the import warned of.</summary>
    private async Task<(string Project, List<string> Warnings)> ImportAsync(byte[]?[] images, byte[]? background, string? sqlBefore = null)
    {
        var (project, plate) = await ProjectAsync(_scratch.Path);
        if (sqlBefore != null)
            Execute(project, sqlBefore);
        string runDir = Path.Combine(_scratch.Path, "plate.Run");
        Write(runDir, images, background);
        var importer = new CellenOneImportService(project);
        await importer.ImportRunAsync(runDir, plate);
        SqlitePools.Release(project);
        return (project, importer.Warnings.ToList());
    }

    [Fact]
    public async Task ADamagedImageIsSkippedAndNamedAndTheOtherCellsAreChecked()
    {
        var (project, warnings) = await ImportAsync([OneCell, TwoCells, OneCell, CutShort], Image());

        Assert.Equal(new Dictionary<int, int?> { [1] = 1, [2] = 2, [3] = 1, [4] = null }, Counts(project));
        Assert.Equal(2, warnings.Count);
        Assert.Equal("1 cell image(s) could not be read, so those cells were not checked for doublets: drop 4.", warnings[0]);
        Assert.StartsWith("1 cell image(s) could not be measured (drop 4: ", warnings[1]);
    }

    /// <summary>The size stored with an image is the image's own, not that of the part its thumbnail shows.</summary>
    [Fact]
    public async Task TheStoredSizeIsTheImagesOwn()
    {
        var (project, plate) = await ProjectAsync(_scratch.Path);
        string runDir = Path.Combine(_scratch.Path, "plate.Run");
        Write(runDir, [OneCell], Image());
        // The cell's position and diameter, which the thumbnail is cut around.
        File.AppendAllText(Path.Combine(runDir, "R_isolated.xls"), "\r\n1\t100\t75\t24\t1.1\t0.95\t88");
        await new CellenOneImportService(project).ImportRunAsync(runDir, plate);
        SqlitePools.Release(project);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT width, height FROM cell_images";
        using var reader = command.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Equal((Width, Height), (reader.GetInt32(0), reader.GetInt32(1)));
    }

    [Fact]
    public async Task ARunWithoutABackgroundImageIsReportedAsNotChecked()
    {
        var (project, warnings) = await ImportAsync([OneCell, TwoCells], background: null);

        Assert.All(Counts(project).Values, count => Assert.Null(count));
        Assert.Contains("no background image", Assert.Single(warnings));
    }

    /// <summary>A run folder copied without all its images: the import names them, and those cells are not checked.</summary>
    [Fact]
    public async Task ImagesTheFolderLacksAreCountedAndNamed()
    {
        var (project, warnings) = await ImportAsync([OneCell, null, null, TwoCells], Image());

        Assert.Equal(new Dictionary<int, int?> { [1] = 1, [2] = null, [3] = null, [4] = 2 }, Counts(project));
        Assert.Equal(
        [
            "2 images that the isolation sheet names are not in the run folder (a folder copied in part, for example): " + $"{ImageName(2)}, {ImageName(3)}.",
            "2 of 4 cells have no brightfield image, so they were not checked for doublets.",
        ], warnings);
    }

    /// <summary>Either check fails (a database trigger refuses its write; a background cut short): the import stands and says so.</summary>
    [Theory]
    [InlineData("CREATE TRIGGER t BEFORE UPDATE OF blob_count ON isolated_cells WHEN NEW.blob_count IS NOT NULL BEGIN SELECT RAISE(ABORT, 'no counts today'); END",
        "The doublet check failed", "no counts today", false)]
    [InlineData("CREATE TRIGGER t BEFORE INSERT ON cell_features BEGIN SELECT RAISE(ABORT, 'no features today'); END",
        "The phenotype features could not be computed", "no features today", true)]
    [InlineData(null, "The run's images could not be read", "not checked for doublets", false)]
    public async Task ACheckThatFailsIsAWarningOfTheImport(string? trigger, string what, string why, bool countsStored)
    {
        var (project, warnings) = await ImportAsync([OneCell, TwoCells], trigger == null ? CutShort : Image(), trigger);

        string warning = Assert.Single(warnings);
        Assert.StartsWith(what, warning);
        Assert.Contains(why, warning);
        Assert.Equal(2, Counts(project).Count);   // the cells are in the project
        Assert.Equal(countsStored, Counts(project).Values.All(count => count != null));
    }

    private static string Info(CellPlateViewerControl viewer) => ((TextBlock)viewer.FindName("InfoText")).Text;

    /// <summary>The viewer on <paramref name="project"/>, reanalysed when asked; <paramref name="read"/> takes what the test needs from it.</summary>
    private static Task<T> InViewerAsync<T>(string project, bool reanalyze, Func<CellPlateViewerControl, Task<T>> read) => Sta.RunAsync(async () =>
    {
        var viewer = new CellPlateViewerControl();
        await viewer.Initialize(project);
        if (reanalyze)
            await (Task)typeof(CellPlateViewerControl).GetMethod("ReanalyzeRunAsync", Private)!.Invoke(viewer, [])!;
        return await read(viewer);
    });

    [Fact]
    public async Task ReanalyzeOfARunThatCannotBeCheckedSaysSoAndKeepsTheEarlierFlags()
    {
        var (project, _) = await ImportAsync([OneCell, TwoCells], background: null);
        Execute(project, "UPDATE isolated_cells SET blob_count = 2 WHERE drop_no = 2");

        string info = await InViewerAsync(project, reanalyze: true, viewer => Task.FromResult(Info(viewer)));
        SqlitePools.Release(project);

        Assert.StartsWith("Nothing was analysed for plate \"Plate 1\"; its earlier flags are unchanged.", info);
        Assert.Contains("no background image", info);
        Assert.DoesNotContain("0 doublet", info);
        Assert.Equal(new Dictionary<int, int?> { [1] = null, [2] = 2 }, Counts(project));
    }

    [Fact]
    public async Task ReanalyzeWhenNoCellImageCanBeReadSaysNothingWasAnalysedAndKeepsEarlierFeatures()
    {
        var (project, _) = await ImportAsync([CutShort, CutShort], Image());
        Execute(project, "UPDATE isolated_cells SET blob_count = 2 WHERE drop_no = 1");
        Execute(project, "INSERT INTO cell_features (cell_id, feature, value) SELECT cell_id, 'area_px', 123.0 FROM isolated_cells WHERE drop_no = 1");

        string info = await InViewerAsync(project, reanalyze: true, viewer => Task.FromResult(Info(viewer)));
        var features = await new CellenOneQueryService(project).GetCellFeaturesAsync(1);
        SqlitePools.Release(project);

        Assert.StartsWith("Nothing was analysed for plate \"Plate 1\"; its earlier flags are unchanged.", info);
        Assert.DoesNotContain("phenotype features updated", info);
        Assert.Contains("drop 1, 2", info);
        Assert.Equal(new Dictionary<int, int?> { [1] = 2, [2] = null }, Counts(project));
        Assert.Equal(123.0, Assert.Single(features).Value);
    }

    [Fact]
    public async Task ReanalyzeReplacesTheFlagsAndCountsTheCellsItChecked()
    {
        var (project, _) = await ImportAsync([OneCell, TwoCells, CutShort], Image());
        Execute(project, "UPDATE isolated_cells SET blob_count = 7");

        string info = await InViewerAsync(project, reanalyze: true, async viewer =>
        {
            await Renders.SaveAsync(viewer, "cell-plate-reanalyzed", 1200, 700);
            return Info(viewer);
        });
        SqlitePools.Release(project);

        Assert.StartsWith("Reanalyzed plate \"Plate 1\": 1 doublet(s) flagged in the 2 of 3 cells checked; phenotype features updated.", info);
        Assert.Contains("drop 3", info);
        Assert.Equal(new Dictionary<int, int?> { [1] = 1, [2] = 2, [3] = null }, Counts(project));
    }

    /// <summary>The tiles of a run with a single cell, a doublet and a cell whose image could not be read.</summary>
    [Fact]
    public async Task ThePlateTellsACellNotCheckedFromACellFoundSingle()
    {
        var (project, _) = await ImportAsync([OneCell, TwoCells, CutShort], Image());

        var (info, badges, tips, detail) = await InViewerAsync(project, reanalyze: false, async viewer =>
        {
            var cells = (List<IsolatedCell>)typeof(CellPlateViewerControl).GetField("_cells", Private)!.GetValue(viewer)!;
            var tiles = (Dictionary<int, Border>)typeof(CellPlateViewerControl).GetField("_tiles", Private)!.GetValue(viewer)!;
            string Badge(IsolatedCell cell) => string.Concat(((Grid)tiles[cell.CellId].Child).Children.OfType<Border>()
                .Where(b => b.HorizontalAlignment == HorizontalAlignment.Right).Select(b => ((TextBlock)b.Child).Text));
            string info = Info(viewer);
            var badges = cells.ToDictionary(c => c.DropNo, Badge);
            var tips = cells.ToDictionary(c => c.DropNo, c => (string)tiles[c.CellId].ToolTip);
            await (Task)typeof(CellPlateViewerControl).GetMethod("SelectCellAsync", Private)!.Invoke(viewer, [cells.Single(c => c.DropNo == 3)])!;
            string detail = ((TextBlock)viewer.FindName("DetailText")).Text;
            await Renders.SaveAsync(viewer, "cell-plate-not-checked", 1200, 700);
            return (info, badges, tips, detail);
        });
        SqlitePools.Release(project);

        Assert.EndsWith("1 not checked for doublets", info);
        Assert.Equal(new Dictionary<int, string> { [1] = "", [2] = "2", [3] = "?" }, badges);
        Assert.DoesNotContain("not checked", tips[1]);
        Assert.Contains("image not checked for doublets", tips[3]);
        Assert.Contains("Cells (img): not checked", detail);
    }
}

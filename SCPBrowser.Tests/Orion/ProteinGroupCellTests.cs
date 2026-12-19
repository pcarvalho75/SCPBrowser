using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The Protein Matrix names each row's protein group whatever the search engine: in the main window (hidden, so its
/// cells are never loaded), once the tab is shown and the window is idle, every row's Protein Group cell holds its
/// accessions, for an Orion project with the search database it carried and for a DIA-NN project given a FASTA; and a
/// row the grid reuses for another protein group once scrolled shows that group, not the one it showed before.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ProteinGroupCellTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("proteingroupcell");

    public void Dispose() => _scratch.Dispose();

    private async Task<(string Project, int Plate)> NewProjectAsync(string name)
    {
        string folder = Path.Combine(_scratch.Path, name);
        Directory.CreateDirectory(Path.Combine(folder, "imports"));
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "1");   // the cells hold few groups
        return (project, plate);
    }

    private async Task<string> OrionProjectAsync()
    {
        var (project, plate) = await NewProjectAsync("orion");
        string orn = Path.Combine(Path.GetDirectoryName(project)!, "imports", "cells.orn");
        OrnFixture.Write(orn);
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = "cells.orn", FileHash = "h", ImportTimestamp = DateTime.Now, CellCount = 3,
                ColumnMappingJson = "{}", Engine = SearchEngines.Orion,
            },
            OrnFixture.Runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(),
            orn, replacedImportId: null);
        await EmbeddedFasta.ImportAsync(project, orn);
        SqlitePools.Release(project);
        return project;
    }

    /// <summary>A DIA-NN project of two runs and <paramref name="groups"/> protein groups, every one in the FASTA it was given.</summary>
    private async Task<string> DiannProjectAsync(int groups)
    {
        var (project, plate) = await NewProjectAsync("diann");
        string report = Path.Combine(Path.GetDirectoryName(project)!, "imports", "report.parquet");
        string Accession(int i) => $"P{10000 + i}";
        string Peptide(int i) => $"PEP{(char)('A' + i / 26 % 26)}{(char)('A' + i % 26)}K";
        await SyntheticReport.WriteAsync(report, Enumerable.Range(0, groups)
            .SelectMany(i => new ReportRow[] { new("r1", Accession(i), Peptide(i), 100 + i), new("r2", Accession(i), Peptide(i), 200 + i) })
            .ToList());
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = "report.parquet", FileHash = "h", ImportTimestamp = DateTime.Now, CellCount = 2,
                ColumnMappingJson = System.Text.Json.JsonSerializer.Serialize(ColumnMapping.CreateDiannDefault()),
            },
            new[] { "r1", "r2" }.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(),
            report, replacedImportId: null);
        string fasta = Path.Combine(Path.GetDirectoryName(project)!, "db.fasta");
        File.WriteAllLines(fasta, Enumerable.Range(0, groups).SelectMany(i => new[]
        {
            $">{(i % 2 == 0 ? "sp" : "tr")}|{Accession(i)}|G{i}_HUMAN Protein {i} OS=Homo sapiens GN=G{i} PE=1 SV=1", "MKKK",
        }));
        await new FastaParserService(project).ImportFastaAsync(fasta);
        SqlitePools.Release(project);
        return project;
    }

    /// <summary>The element itself when it is a <typeparamref name="T"/>, else its first such descendant.</summary>
    private static T? Descendant<T>(System.Windows.DependencyObject? element) where T : System.Windows.DependencyObject
    {
        if (element == null)
            return null;
        if (element is T found)
            return found;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (Descendant<T>(VisualTreeHelper.GetChild(element, i)) is T child)
                return child;
        return null;
    }

    /// <summary>A realized Protein Group cell: the row's group, the cell's text, and the cell itself.</summary>
    private sealed record Cell(string Group, string Text, TextBlock Block);

    /// <summary>The realized Protein Group cells of the grid, in row order.</summary>
    private static List<Cell> RealizedCells(DataGrid grid)
    {
        var column = grid.Columns.First(c => Equals(c.Header, "Protein Group"));
        var cells = new List<Cell>();
        foreach (var item in grid.Items)
            if (Descendant<TextBlock>(column.GetCellContent(item)) is TextBlock block)
                cells.Add(new Cell(((System.Data.DataRowView)item)["Protein Group"]?.ToString() ?? "", block.Text, block));
        return cells;
    }

    private static async Task IdleAsync()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// The realized Protein Group cells of the main window's Protein Matrix once the tab is shown and the window is idle,
    /// and, when <paramref name="scroll"/>, again once it is scrolled to the last row; the matrix is pictured each time.
    /// </summary>
    private static async Task<(List<Cell> Shown, List<Cell> Scrolled)> ProteinGroupCellsAsync(string project, string picture, bool scroll)
    {
        return await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                // The Protein Matrix as the scripted run pictures it: the tab selected and the window idle.
                var (_, show) = ((IScriptHost)window).Pictures().First(p => p.Name == "Protein Matrix");
                await show();
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                Assert.True(await LoadProject.UntilAsync(() => grid.Items.Count > 0 && grid.Columns.Any(c => Equals(c.Header, "Protein Group"))),
                    "the Protein Matrix never showed its rows: columns " + string.Join(", ", grid.Columns.Select(c => c.Header)));
                await IdleAsync();
                var shown = RealizedCells(grid);
                Renders.Save(matrix, picture, matrix.ActualWidth, matrix.ActualHeight);
                if (!scroll)
                    return (shown, new List<Cell>());

                grid.ScrollIntoView(grid.Items[grid.Items.Count - 1]);
                grid.UpdateLayout();
                await IdleAsync();
                var scrolled = RealizedCells(grid);
                Renders.Save(matrix, picture + "-scrolled", matrix.ActualWidth, matrix.ActualHeight);
                return (shown, scrolled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void EachCellShowsItsGroup(IReadOnlyList<Cell> cells)
    {
        Assert.NotEmpty(cells);
        Assert.All(cells, cell => Assert.False(string.IsNullOrEmpty(cell.Group)));
        Assert.Equal(cells.Select(c => c.Group.Replace(";", "; ")), cells.Select(c => c.Text));
    }

    [Fact]
    public async Task AnOrionProjectShowsEachRowsProteinGroup()
    {
        string project = await OrionProjectAsync();

        var (shown, _) = await ProteinGroupCellsAsync(project, "g12-protein-matrix-orion", scroll: false);
        SqlitePools.Release(project);

        // Group C has no amount in any run, so it has no row.
        Assert.Equal([OrnFixture.GroupA, OrnFixture.GroupB, OrnFixture.GroupK], shown.Select(c => c.Group));
        EachCellShowsItsGroup(shown);
    }

    [Fact]
    public async Task ADiannProjectWithAFastaShowsEachRowsProteinGroupAlsoOnRowsReusedByScrolling()
    {
        string project = await DiannProjectAsync(groups: 150);

        var (shown, scrolled) = await ProteinGroupCellsAsync(project, "g12-protein-matrix-diann", scroll: true);
        SqlitePools.Release(project);

        EachCellShowsItsGroup(shown);
        EachCellShowsItsGroup(scrolled);
        Assert.Contains(scrolled, c => c.Group == "P10149");                         // scrolled to the last row
        Assert.Contains(scrolled, c => shown.Any(s => ReferenceEquals(s.Block, c.Block) && s.Group != c.Group));   // a reused row
    }
}

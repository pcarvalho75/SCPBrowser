using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The import dialog, Orion first: it is titled Import Search Results and its picker opens on Orion's results. A picked
/// file shows its engine: Orion with its mark, version, q limit, search database and Parallax count, or a DIA-NN report.
/// The fixture, its twin (no provenance, no search database) and a DIA-NN report each import to the end; the fixture
/// brings its search database, the twin asks for one. The dialog is built and drawn to pictures (Renders), never
/// shown; its messages and the FASTA picker are answered by the test.
/// </summary>
public sealed class ImportDialogOrionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed record Project(string Folder, string Path);

    private static async Task<Project> ProjectAsync()
    {
        string folder = TestData.NewScratchFolder("import-orion");
        string path = System.IO.Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("orion import", "");
        await new PlateService(path).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(path);
        return new Project(folder, path);
    }

    private sealed record Imported(bool Written, string? Engine, string Strip, string Badge, int Runs,
        List<(string Caption, string Text)> Messages);

    /// <summary>
    /// Picks <paramref name="file"/> as Browse does (Yes to every question, <paramref name="fasta"/> for the FASTA
    /// picker), draws the dialog as the pick leaves it to <paramref name="picture"/>, then gives every run a condition
    /// and writes the import.
    /// </summary>
    private static async Task<Imported> ImportAsync(Project p, string file, string picture, string? fasta = null)
    {
        var messages = new List<(string, string)>();
        var result = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(p.Path), new PlateService(p.Path), p.Folder);
            try
            {
                dialog.ShowMessage = (text, caption, _, _) => { messages.Add((caption, text)); return MessageBoxResult.Yes; };
                dialog.PickFasta = () => fasta!;
                await dialog.Loading;
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [file])!;
                await Renders.SaveAsync((FrameworkElement)dialog.Content, picture, 950, 750);
                string strip = ((TextBlock)dialog.FindName("EngineDetails")).Text;
                string badge = ((TextBlock)dialog.FindName("EngineName")).Text;
                int runs = dialog.RawFiles.Count;

                foreach (var run in dialog.RawFiles)
                    run.BiologicalCondition = "A";
                bool written = await (Task<bool>)typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!.Invoke(dialog, [])!;
                return new Imported(written, dialog.ImportedEngine, strip, badge, runs, messages);
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(p.Path);
        return result;
    }

    private static (string Engine, string? Version, int Runs) Stored(Project p)
    {
        using var connection = new SqliteConnection($"Data Source={p.Path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT engine, engine_version, (SELECT COUNT(*) FROM raw_files) FROM parquet_imports";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        var stored = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2));
        Assert.False(reader.Read());
        return stored;
    }

    private static async Task<int> AnnotationsAsync(Project p)
    {
        int count = (await new FastaParserService(p.Path).GetAllAnnotationsAsync()).Count;
        SqlitePools.Release(p.Path);
        return count;
    }

    [Fact]
    public void TheDialogIsTitledForSearchResultsAndItsPickerOpensOnOrion()
    {
        var picker = ImportParquetDialog.NewFilePicker();
        Assert.Equal(["Orion results (*.orn)", "*.orn"], picker.Filter.Split('|').Take(2));
        Assert.Equal(1, picker.FilterIndex);
        Assert.Equal("Select Search Results", picker.Title);
        Assert.Contains("DIA-NN reports (*.parquet)|*.parquet", picker.Filter);

        string folder = TestData.NewScratchFolder("import-title");
        string project = Path.Combine(folder, "project.db");
        string title = Sta.Run(() =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder);
            try
            {
                return dialog.Title;
            }
            finally
            {
                dialog.Close();
            }
        });
        Assert.Equal("Import Search Results", title);
    }

    [Fact]
    public async Task TheFixtureShowsOrionAndImportsWithItsSearchDatabase()
    {
        var project = await ProjectAsync();
        string orn = Path.Combine(TestData.NewScratchFolder("import-orion-file"), "cells.orn");
        OrnFixture.Write(orn);

        var imported = await ImportAsync(project, orn, "import-dialog-orion");

        Assert.True(imported.Written, string.Join(" | ", imported.Messages));
        Assert.Equal(("Orion", "version 1.0.0.7 · q limit 1% · search database fixture.fasta included · 1 ID added by Parallax (included)"),
            (imported.Badge, imported.Strip));
        Assert.Equal(3, imported.Runs);
        Assert.Equal(SearchEngines.Orion, imported.Engine);
        Assert.Equal((SearchEngines.Orion, "1.0.0.7", 3), Stored(project));
        Assert.True(File.Exists(Path.Combine(project.Folder, "imports", "cells.orn")));
        Assert.Empty(Directory.GetFiles(Path.Combine(project.Folder, "imports"), "*importing*"));
        Assert.Equal(("Search Database", "The search database fixture.fasta, carried in cells.orn, was imported: 4 proteins."),
            imported.Messages[^1]);
        Assert.Equal(4, await AnnotationsAsync(project));
    }

    [Fact]
    public async Task TheTwinShowsNoSearchDatabaseAndAsksForOneAfterItsImport()
    {
        var project = await ProjectAsync();
        string folder = TestData.NewScratchFolder("import-orion-twin");
        string twin = Path.Combine(folder, "twin.orn");
        OrnFixture.WriteTwin(twin);
        string fasta = Path.Combine(folder, "chosen.fasta");
        File.WriteAllText(fasta, OrnFixture.FastaText());

        var imported = await ImportAsync(project, twin, "import-dialog-orion-twin", fasta);

        Assert.True(imported.Written, string.Join(" | ", imported.Messages));
        Assert.Equal(("Orion", "version 1.0.0.7 · q limit 1% · no search database included"), (imported.Badge, imported.Strip));
        Assert.Equal((SearchEngines.Orion, "1.0.0.7", 3), Stored(project));
        var (caption, text) = imported.Messages[^1];
        Assert.Equal("Search Database", caption);
        Assert.StartsWith("twin.orn does not include the search database (FASTA) it was searched with: ", text);
        Assert.EndsWith("\n\nChoose it now?", text);
        Assert.Equal(4, await AnnotationsAsync(project));
    }

    [Fact]
    public async Task ADiannReportShowsDiannAndImportsAsBefore()
    {
        var project = await ProjectAsync();
        string report = Path.Combine(TestData.NewScratchFolder("import-diann-file"), "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r1", "P1", "PEPTIDEA", 100), new("r2", "P1", "PEPTIDEA", 200)]);

        var imported = await ImportAsync(project, report, "import-dialog-diann");

        Assert.True(imported.Written, string.Join(" | ", imported.Messages));
        Assert.Equal(("DIA-NN report", ""), (imported.Badge, imported.Strip));
        Assert.Equal(SearchEngines.DiaNn, imported.Engine);
        Assert.Equal((SearchEngines.DiaNn, null, 2), Stored(project));
        Assert.DoesNotContain(imported.Messages, m => m.Caption == "Search Database");
        Assert.Equal(0, await AnnotationsAsync(project));
    }

    [Fact]
    public async Task ARefusedOrionResultShowsThePackagesMessageWithoutAskingToCopyIt()
    {
        var project = await ProjectAsync();
        string refused = Path.Combine(TestData.NewScratchFolder("import-orion-refused"), "other-format.orn");
        OrnFixture.WriteRefused(refused);
        string expectedRefusal = SearchResultFormat.Detect(refused).Refusal!;
        var messages = new List<(string Caption, string Text)>();

        var (runs, stripVisible) = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project.Path), new PlateService(project.Path), project.Folder);
            try
            {
                dialog.ShowMessage = (text, caption, _, _) => { messages.Add((caption, text)); return MessageBoxResult.Yes; };
                await dialog.Loading;
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [refused])!;
                return (dialog.RawFiles.Count, ((UIElement)dialog.FindName("EngineStrip")).Visibility == Visibility.Visible);
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(project.Path);

        Assert.Single(messages);
        Assert.Equal("Preview Error", messages[0].Caption);
        Assert.Contains(expectedRefusal, messages[0].Text);
        Assert.Equal(0, runs);
        Assert.False(stripVisible);
    }

    [Fact]
    public async Task AnOrionResultIsKeptBesideAnotherFileOfItsNameAndReadByItsOwnEngine()
    {
        var project = await ProjectAsync();
        var service = new ParquetDataService(project.Path);
        int plateId = (await new PlateService(project.Path).GetPlatesAsync())[0].PlateId;
        await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plateId, FileName = "earlier.orn", FileHash = "earlier", ImportTimestamp = DateTime.Now,
            Engine = SearchEngines.Orion,
        });
        SqlitePools.Release(project.Path);

        string imports = Path.Combine(project.Folder, "imports");
        Directory.CreateDirectory(imports);
        string existing = Path.Combine(imports, "cells.orn");
        await SyntheticReport.WriteAsync(existing, [new("r1", "P1", "PEPTIDEA", 100)]);
        string outside = Path.Combine(TestData.NewScratchFolder("import-orion-outside"), "cells.orn");
        OrnFixture.Write(outside);
        var messages = new List<(string Caption, string Text)>();

        var (runs, stripVisible) = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project.Path), new PlateService(project.Path), project.Folder);
            try
            {
                dialog.ShowMessage = (text, caption, _, _) => { messages.Add((caption, text)); return MessageBoxResult.Yes; };
                await dialog.Loading;
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [outside])!;
                return (dialog.RawFiles.Count, ((UIElement)dialog.FindName("EngineStrip")).Visibility == Visibility.Visible);
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(project.Path);

        // The answer keeps both files: the picked one is read, by its own engine, whatever the folder's file of that name is.
        Assert.Equal(["File Already Exists"], messages.Select(m => m.Caption));
        Assert.Contains("stored as cells_1.orn", messages[0].Text);
        Assert.Equal(3, runs);
        Assert.True(stripVisible);
    }
}

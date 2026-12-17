using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A project shows one reading of a gene that has two rows in its Excel matrix: the analyses read the value its stored
/// quantities hold. An import made before the rows were added together keeps the last row's value until the file is
/// imported again, and the open names the genes concerned; a newer import holds the sum everywhere.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class GeneMatrixReadingTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("genematrixreading");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static double StoredValue(string project, string gene, string run)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT q.median_intensity FROM protein_quant_summary q JOIN raw_files rf ON rf.raw_file_id = q.raw_file_id " +
                              "WHERE q.protein_id = @gene AND rf.raw_file_name = @run";
        command.Parameters.AddWithValue("@gene", gene);
        command.Parameters.AddWithValue("@run", run);
        return Convert.ToDouble(command.ExecuteScalar());
    }

    /// <summary>A project holding one Excel import: GENE1 has two rows (10 then 100 in run1.raw), GENE2 one.</summary>
    private async Task<string> ProjectWithARepeatedGeneAsync()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("gene matrix", "");
        string source = Path.Combine(_folder, "source.xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(source,
        [
            ["Genes", @"C:\data\A549\run1.raw", @"C:\data\HeLa\run2.raw"],
            ["GENE1", 10.0, null],
            ["GENE2", 5.0, 7.0],
            ["GENE1", 100.0, 3.0],
        ]);
        var data = XlsxGeneMatrixParser.Parse(source);
        var runs = data.RawFileNames.Select(r => new RawFileInfo
        {
            RawFileName = r,
            BiologicalCondition = data.BiologicalConditionPerFile[r],
            ProteinCount = data.ProteinCountPerFile[r],
            PeptideCount = data.PeptideCountPerFile[r],
            TotalIonCurrent = data.TotalIonCurrentPerFile[r],
        }).ToList();
        await GeneMatrixImport.ImportAsync(new ParquetDataService(project), _folder, source, data, runs, plateId: null);
        SqlitePools.Release(project);
        return project;
    }

    /// <summary>Opens the project and returns the value the analyses read for GENE1 in run1.raw, and the messages of the open.</summary>
    private static async Task<(double Analysis, double Total, List<AppMessage> Messages)> OpenAsync(string project)
    {
        double analysis = double.NaN, total = double.NaN;
        List<AppMessage> messages = [];
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                int before = AppMessageBox.RecordedMessages.Count;
                await LoadProject.OpenAsync(window, project);
                messages = AppMessageBox.RecordedMessages.Skip(before).ToList();
                var data = ProjectWindow.Field<MainControl>(window, "MainControlTab").AnalysisData!;
                analysis = data.ProteinQuantMatrix["GENE1"]["run1.raw"];
                total = data.TotalIonCurrentPerFile["run1.raw"];
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        return (analysis, total, messages);
    }

    [Fact]
    public async Task AnOlderImportKeepsItsStoredReadingAndTheOpenNamesTheGene()
    {
        // As an import of the earlier program left it: no rule recorded, and the last row's value stored.
        string project = await ProjectWithARepeatedGeneAsync();
        Execute(project, "UPDATE parquet_imports SET column_mapping = '{\"source\":\"xlsx-gene-matrix\"}'");
        Execute(project, "UPDATE protein_quant_summary SET median_intensity = 100, mean_intensity = 100 WHERE protein_id = 'GENE1' " +
                         "AND raw_file_id = (SELECT raw_file_id FROM raw_files WHERE raw_file_name = 'run1.raw')");

        var (analysis, total, messages) = await OpenAsync(project);

        Assert.Equal(StoredValue(project, "GENE1", "run1.raw"), analysis);
        Assert.Equal(100.0, analysis);
        Assert.Equal(105.0, total);   // the run's total is the sum of the values it is read with
        var notice = Assert.Single(messages, m => m.Caption == "Repeated genes");
        Assert.Contains("GENE1", notice.Text);
        Assert.Contains("Import the file again", notice.Text);
    }

    [Fact]
    public async Task ANewerImportHoldsTheSumEverywhereAndTheOpenSaysNothing()
    {
        string project = await ProjectWithARepeatedGeneAsync();

        var (analysis, total, messages) = await OpenAsync(project);

        Assert.Equal(StoredValue(project, "GENE1", "run1.raw"), analysis);
        Assert.Equal(110.0, analysis);
        Assert.Equal(115.0, total);
        Assert.DoesNotContain(messages, m => m.Caption == "Repeated genes");
    }
}

using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The numbers of an Excel matrix that are stored as text: one decimal comma or one decimal point is read; text that could
/// be two numbers is not guessed, it is counted and its samples are named before the import. A project imported before the
/// rule keeps its quantities, and the open says what its file holds beyond them.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class GeneMatrixTextNumberTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly ScratchFolder _scratch = TestData.Scratch("genematrixtext");

    public void Dispose() => _scratch.Dispose();

    private const string Run1 = @"C:\data\A549\run1.raw", Run2 = @"C:\data\HeLa\run2.raw";

    private string Matrix(params object?[][] rows)
    {
        string path = Path.Combine(_scratch.Path, Guid.NewGuid().ToString("N") + ".xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(path, [["Genes", Run1, Run2], .. rows]);
        return path;
    }

    [Fact]
    public void ATextNumberWithADecimalCommaIsRead()
    {
        var data = XlsxGeneMatrixParser.Parse(Matrix(["ACTB", "1234,5", 10.0], ["GAPDH", "0,05", "7.25"], ["KRT1", "1234", "1,5E3"]));

        Assert.Equal((3, 3), (data.ProteinCountPerFile["run1.raw"], data.ProteinCountPerFile["run2.raw"]));
        Assert.Equal(1234.5, data.ProteinQuantMatrix["ACTB"]["run1.raw"]);
        Assert.Equal(0.05, data.ProteinQuantMatrix["GAPDH"]["run1.raw"]);
        Assert.Equal(1500, data.ProteinQuantMatrix["KRT1"]["run2.raw"]);
        Assert.Equal(1234.5 + 0.05 + 1234, data.TotalIonCurrentPerFile["run1.raw"], 9);
        Assert.Equal(10 + 7.25 + 1500, data.TotalIonCurrentPerFile["run2.raw"], 9);
    }

    [Fact]
    public async Task TextThatCouldBeTwoNumbersIsCountedAndItsSamplesAreNamedAtThePick()
    {
        string path = Matrix(["ACTB", "1.234,5", 10.0], ["GAPDH", "1,234.5", 20.0], ["KRT1", "1,234,567", "low"], ["VIM", "8,5", "NA"], ["TTN", 3.0, "#N/A"]);
        using var messages = TestMessages.Start();

        string summary = await Sta.RunAsync(() =>
        {
            var dialog = new ImportGeneMatrixDialog(new ParquetDataService(), new PlateService(""), _scratch.Path);
            try
            {
                typeof(ImportGeneMatrixDialog).GetMethod("PickFile", Private)!.Invoke(dialog, [path]);
                return Task.FromResult(ProjectWindow.Field<System.Windows.Controls.TextBlock>(dialog, "SummaryText").Text);
            }
            finally
            {
                dialog.Close();
            }
        });

        var message = Assert.Single(messages);
        Assert.Equal("Cells Not Read", message.Caption);
        Assert.StartsWith("4 cells of this matrix hold text that cannot be read as one number, so these genes count as not detected there:", message.Text);
        Assert.Contains("run1.raw: 3 (\"1.234,5\" for ACTB)", message.Text);
        Assert.Contains("run2.raw: 1 (\"low\" for KRT1)", message.Text);
        Assert.StartsWith("2 samples", summary);   // the import stays possible
    }

    [Theory]
    [InlineData("1,234", "2,5", 1.234, 0)]      // a decimal comma no one could take for thousands settles the file
    [InlineData("1,234", "2.5", null, 1)]       // without one, 1,234 is a thousand or one and a bit
    [InlineData("0,234", "2.5", 0.234, 0)]      // no thousand starts with 0
    [InlineData("12345,678", "2.5", 12345.678, 0)]
    [InlineData("1.234", "2.5", 1.234, 0)]      // a point is the decimal separator, as it always was
    [InlineData("1.234", "2,5", null, 1)]       // unless the file writes its decimals with a comma
    public void AThousandsShapeIsReadOnlyWhenTheFileSaysWhichItIs(string text, string other, double? expected, int unread)
    {
        var notes = new GeneMatrixNotes();
        var data = XlsxGeneMatrixParser.Parse(Matrix(["ACTB", text, other], ["GAPDH", 1.0, 1.0]), notes);

        double? read = data.ProteinQuantMatrix.TryGetValue("ACTB", out var row) && row.TryGetValue("run1.raw", out double value) ? value : null;
        Assert.Equal(expected, read);
        Assert.Equal(unread, notes.Unread.Sum(sample => sample.Count));
        Assert.Equal(2.5, data.ProteinQuantMatrix["ACTB"]["run2.raw"]);
    }

    /// <summary>
    /// A project the released program made from a matrix with a decimal comma: the open keeps the stored numbers and says
    /// that the file holds more; the same project with today's record reads them.
    /// </summary>
    [Fact]
    public async Task AnEarlierImportKeepsItsNumbersAndTheOpenSaysWhatItLeftOut()
    {
        string folder = Path.Combine(_scratch.Path, "project");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("text numbers", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        File.Copy(Matrix(["ACTB", "1234,5", 10.0], ["GAPDH", 5.0, 7.0]), Path.Combine(imports, "matrix.xlsx"));
        var service = new ParquetDataService(project);
        int import = await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "matrix.xlsx", FileHash = "", ImportTimestamp = DateTime.Now,
            ColumnMappingJson = "{\"source\":\"xlsx-gene-matrix\",\"repeatedGenes\":\"summed\"}",
        });
        await service.InsertRawFilesAsync(import, [new() { RawFileName = "run1.raw", PlateId = plate }, new() { RawFileName = "run2.raw", PlateId = plate }]);
        SqlitePools.Release(project);

        async Task<(double Total, List<AppMessage> Messages)> OpenAsync()
        {
            using var messages = TestMessages.Start();
            double total = await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    await ProjectWindow.OpenAsync(window, project);
                    return ProjectWindow.Field<MainControl>(window, "MainControlTab").LoadedData!.TotalIonCurrentPerFile["run1.raw"];
                }
                finally
                {
                    window.Close();
                }
            });
            SqlitePools.Release(project);
            return (total, messages.Where(m => m.IsProblem).ToList());
        }

        var earlier = await OpenAsync();
        Assert.Equal(5.0, earlier.Total);
        var notice = Assert.Single(earlier.Messages);
        Assert.Equal("Cells Not Read", notice.Caption);
        Assert.StartsWith("The import of matrix.xlsx left out numbers written as text with a decimal comma: 1 in 1 of its samples (\"1234,5\" for ACTB in run1.raw, for one)", notice.Text);
        Assert.Contains("Import the file again", notice.Text);

        using (var connection = new SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE parquet_imports SET column_mapping = @mapping";
            command.Parameters.AddWithValue("@mapping", GeneMatrixImport.ColumnMapping);
            command.ExecuteNonQuery();
        }
        var today = await OpenAsync();
        Assert.Equal(1239.5, today.Total);
        Assert.Empty(today.Messages);
    }
}

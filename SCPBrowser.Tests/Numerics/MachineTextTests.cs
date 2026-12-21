using System.Globalization;
using System.Reflection;
using Parquet;
using Parquet.Schema;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// What a program wrote reads the same on every computer: a quantity a report stores as text is read with a dot
/// decimal under a decimal-comma culture (1.5 is 1.5, not 15), by the report reader and by the coverage reader alike,
/// and a date the program stored in its round-trip form reads as that date under a culture with another calendar.
/// </summary>
public class MachineTextTests
{
    /// <summary>Runs <paramref name="body"/> with <paramref name="culture"/> as the current culture (it flows into its tasks).</summary>
    private static async Task InCultureAsync(string culture, Func<Task> body)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try { await body(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    /// <summary>A report whose quantity column is text: run A has P1 at "1.5" and P2 at "1500.25".</summary>
    private static async Task<string> TextQuantityReportAsync()
    {
        string path = Path.Combine(TestData.NewScratchFolder("textquantity"), "report.parquet");
        var fields = new DataField[]
        {
            new DataField<string>("Run"), new DataField<string>("Protein.Group"), new DataField<string>("Protein.Ids"),
            new DataField<string>("Genes"), new DataField<string>(ColumnMapping.DefaultPeptideColumn),
            new DataField<string>("Modified.Sequence"), new DataField<string>(ColumnMapping.DefaultQuantityColumn),
            new DataField<float>("Q.Value"), new DataField<float>("PG.Q.Value"),
        };
        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(new ParquetSchema(fields), stream);
        using var group = writer.CreateRowGroup();
        await group.WriteAsync(fields[0], new[] { "A", "A" });
        await group.WriteAsync(fields[1], new[] { "P1", "P2" });
        await group.WriteAsync(fields[2], new[] { "P1", "P2" });
        await group.WriteAsync(fields[3], new[] { "G1", "G2" });
        await group.WriteAsync(fields[4], new[] { "PEPTIDEAK", "PEPTIDEBK" });
        await group.WriteAsync(fields[5], new[] { "PEPTIDEAK", "PEPTIDEBK" });
        await group.WriteAsync(fields[6], new[] { "1.5", "1500.25" });
        await group.WriteAsync(fields[7], new ReadOnlyMemory<float>(new[] { 0.001f, 0.001f }));
        await group.WriteAsync(fields[8], new ReadOnlyMemory<float>(new[] { 0.001f, 0.001f }));
        return path;
    }

    [Fact]
    public async Task TheReportReaderReadsATextQuantityWithADotDecimalUnderADecimalCommaCulture()
    {
        string path = await TextQuantityReportAsync();
        ProteomicsData data = null!;

        await InCultureAsync("de-DE", async () =>
            data = await new ParquetDataService().LoadParquetFileAsync(path, SyntheticReport.Mapping));

        Assert.Equal(1.5, data.ProteinQuantMatrix["P1"]["A"]);
        Assert.Equal(1500.25, data.ProteinQuantMatrix["P2"]["A"]);
        Assert.Equal(1501.75, data.TotalIonCurrentPerFile["A"]);
    }

    [Fact]
    public async Task TheCoverageReaderReadsATextQuantityWithADotDecimalUnderADecimalCommaCulture()
    {
        string path = await TextQuantityReportAsync();
        var read = typeof(ProteinCoverageService).GetMethod("ReadRowsAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var quantities = new Dictionary<string, double>();

        await InCultureAsync("de-DE", () => (Task)read.Invoke(null, [path, 1.0, 1.0,
            new Action<string, string, string, double>((run, protein, peptide, quantity) => quantities[protein] = quantity), null])!);

        Assert.Equal(1.5, quantities["P1"]);
        Assert.Equal(1500.25, quantities["P2"]);
    }

    [Fact]
    public async Task AStoredDateReadsAsTheSameDateUnderACultureWithAnotherCalendar()
    {
        string path = Path.Combine(TestData.NewScratchFolder("storeddate"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("stored date", "");
        ProjectInfo info = null!;

        // Thai uses the Buddhist calendar, 543 years ahead of the Gregorian one.
        await InCultureAsync("th-TH", async () => info = await new ProjectDatabaseService(path).GetProjectInfoAsync());
        SqlitePools.Release(path);

        Assert.InRange(info.CreatedDate, DateTime.Now.AddDays(-1), DateTime.Now.AddDays(1));
        Assert.InRange(info.LastModified, DateTime.Now.AddDays(-1), DateTime.Now.AddDays(1));
    }

    [Fact]
    public async Task TheHelperReadsTextInvariantlyAndNumbersAsBefore()
    {
        await InCultureAsync("de-DE", () =>
        {
            Assert.True(MachineText.TryParseQuantity("1.5", out double dot));
            Assert.Equal(1.5, dot);
            // A comma is never taken for a thousands separator: refused, not read as 15.
            Assert.False(MachineText.TryParseQuantity("1,5", out _));
            Assert.False(MachineText.TryParseQuantity(null, out _));
            // A number column is read back from its own text, as before.
            Assert.True(MachineText.TryParseQuantity(1.1f, out double widened));
            Assert.Equal(double.Parse(1.1f.ToString()), widened);

            Assert.True(MachineText.TryParseRoundTripDate("2026-02-03T10:48:36.0000000", out var run));
            Assert.Equal(new DateTime(2026, 2, 3, 10, 48, 36), run);
            Assert.True(MachineText.TryParseRoundTripDate("2026-02-03", out var day));
            Assert.Equal(new DateTime(2026, 2, 3), day);
            // Machine text in another order of day and month is not guessed at.
            Assert.False(MachineText.TryParseRoundTripDate("2/3/2026 10:48:36 AM", out _));
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void TextThatIsNotAFiniteQuantityIsRefused(string text)
    {
        Assert.False(MachineText.TryParseQuantity(text, out _));
    }
}

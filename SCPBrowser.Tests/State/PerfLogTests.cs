using System.Globalization;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>The timing log is one switch for the whole process, so the tests that turn it on never run beside others.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingLogCollection
{
    public const string Name = "Timing log";
}

[Collection(TimingLogCollection.Name)]
public sealed class PerfLogTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("perflog");

    public void Dispose()
    {
        PerfLog.Stop();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private static string[] DataLines(string path) =>
        File.ReadAllLines(path).Where(l => l.Length > 0 && !l.StartsWith('#')).ToArray();

    [Fact]
    public void WithoutTheOptionNothingIsWrittenAndTheSharedScopeKeepsNoDetail()
    {
        Assert.True(PerfLog.ConfigureFromArgs(["--other", "value"], out string? error));
        Assert.Null(error);
        Assert.False(PerfLog.Enabled);
        Assert.Null(PerfLog.FilePath);

        // Call sites append to the detail on every pass; while the log is off that must not accumulate anywhere.
        for (int i = 0; i < 3; i++)
        {
            using var scope = PerfLog.Stage("filter", "first");
            scope.Detail += " more";
            Assert.Null(scope.Detail);
        }
    }

    [Fact]
    public void RequestedPathIsTheNextArgumentUnlessItIsAnotherOption()
    {
        Assert.Null(PerfLog.RequestedPath(null));
        Assert.Null(PerfLog.RequestedPath(["--script", "a.json"]));
        Assert.Equal(@"C:\logs\t.log", PerfLog.RequestedPath(["--perf", @"C:\logs\t.log"]));
        Assert.Equal(@"C:\logs\t.log", PerfLog.RequestedPath(["--script", "a.json", "--PERF", @"C:\logs\t.log"]));
        Assert.Equal(PerfLog.DefaultPath, PerfLog.RequestedPath(["--perf"]));
        Assert.Equal(PerfLog.DefaultPath, PerfLog.RequestedPath(["--perf", "--script", "a.json"]));
    }

    [Fact]
    public void PerfOptionWritesAHeaderThenOneTabSeparatedLinePerStage()
    {
        string path = Path.Combine(_folder, "sub", "perf.log");
        Assert.True(PerfLog.ConfigureFromArgs(["--perf", path], out string? error), error);
        Assert.True(PerfLog.Enabled);
        Assert.Equal(Path.GetFullPath(path), PerfLog.FilePath);

        using (var scope = PerfLog.Stage("parse", "files=1"))
        {
            scope.Detail += " runs=113";
        }
        using (PerfLog.Stage("redraw", "view=qc\truns=2\r\nnext")) { }
        PerfLog.Write("pca", 12.34, null);
        PerfLog.Stop();

        string[] all = File.ReadAllLines(path);
        Assert.StartsWith("# SCPBrowser ", all[0]);
        Assert.Equal("# time\tstage\tms\tdetail", all[1]);

        string[] lines = DataLines(path);
        Assert.Equal(3, lines.Length);
        string[][] fields = lines.Select(l => l.Split('\t')).ToArray();
        Assert.All(fields, f => Assert.Equal(4, f.Length));
        Assert.Equal(["parse", "redraw", "pca"], fields.Select(f => f[1]).ToArray());
        Assert.All(fields, f => Assert.True(
            DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out _), f[0]));
        Assert.All(fields, f => Assert.True(double.Parse(f[2], CultureInfo.InvariantCulture) >= 0));
        Assert.Equal("files=1 runs=113", fields[0][3]);
        Assert.Equal("view=qc runs=2  next", fields[1][3]);
        Assert.Equal("12.3", fields[2][2]);
        Assert.Equal("", fields[2][3]);
    }

    [Fact]
    public void ScopeWritesItsLineOnceEvenWhenDisposedTwice()
    {
        string path = Path.Combine(_folder, "perf.log");
        PerfLog.Start(path);
        var scope = PerfLog.Stage("hvp");
        scope.Dispose();
        scope.Dispose();
        PerfLog.Stop();

        Assert.Single(DataLines(path));
    }

    [Fact]
    public void DurationsAreWrittenWithAPointUnderACommaCulture()
    {
        string path = Path.Combine(_folder, "perf.log");
        CultureInfo saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
            PerfLog.Start(path);
            PerfLog.Write("umap", 1234.5, "runs=90");
            PerfLog.Stop();
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }

        string[] fields = DataLines(path).Single().Split('\t');
        Assert.Equal("1234.5", fields[2]);
    }

    [Fact]
    public void LogAppendsAcrossSessionsInsteadOfReplacingTheFile()
    {
        string path = Path.Combine(_folder, "perf.log");
        PerfLog.Start(path);
        PerfLog.Write("open", 1, null);
        PerfLog.Stop();
        PerfLog.Start(path);
        PerfLog.Write("open", 2, null);
        PerfLog.Stop();

        Assert.Equal(2, DataLines(path).Length);
        Assert.Equal(2, File.ReadAllLines(path).Count(l => l.StartsWith("# SCPBrowser ")));
    }

    [DataFact]
    public async Task OneFilterPassOnGroundTruth2WritesOneFilterLineAndOneHvpLine()
    {
        string project = Path.Combine(_folder, "project.db");
        File.Copy(TestData.RequireFile("groundtruth2", "project.db"), project);
        var parquet = new ParquetDataService(project);
        var filter = new DataFilterService();
        filter.SetOriginalData(GroundTruth2.Data);
        filter.SelectedPlateIds = [1];

        string path = Path.Combine(_folder, "perf.log");
        PerfLog.Start(path);
        await filter.ApplyFiltersAsync(parquet);
        PerfLog.Stop();

        string[][] fields = DataLines(path).Select(l => l.Split('\t')).ToArray();
        string[] filterLine = Assert.Single(fields, f => f[1] == "filter");
        string[] hvpLine = Assert.Single(fields, f => f[1] == "hvp");
        int runs = GroundTruth2.Data.RawFileNames.Count;
        Assert.Matches($"^runs in={runs} out={filter.FilteredData.RawFileNames.Count} allocated=[0-9]+ MB$", filterLine[3]);
        Assert.StartsWith($"runs={filter.FilteredData.RawFileNames.Count} proteins=", hvpLine[3]);
    }
}

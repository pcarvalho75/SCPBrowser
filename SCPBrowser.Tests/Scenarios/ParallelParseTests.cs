using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using Parquet;
using Parquet.Schema;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>
/// A report is parsed off the UI thread, its row groups decoded in parallel and gathered in file order, and several
/// reports are read at the same time and merged in their order: the loaded data is the same, down to the order of
/// every collection and the bits of every sum, as the one-row-group-at-a-time reading gave, and the UI thread stays free.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class ParallelParseTests(ITestOutputHelper output)
{
    private static readonly ColumnMapping Mapping = new()
    {
        RawFileColumn = "Run",
        ProteinGroupColumn = "Protein.Group",
        PeptideColumn = ColumnMapping.DefaultPeptideColumn,
        TotalIonCurrentColumn = ColumnMapping.DefaultQuantityColumn,
    };

    /// <summary>
    /// Everything a load produces, in the order each collection enumerates it, with every double by its bits: two loads
    /// with the same hash hand the analyses the same data in the same order.
    /// </summary>
    public static string ContentHash(ProteomicsData d, long rowsFiltered)
    {
        var b = new StringBuilder();
        void Line(params object?[] parts) => b.Append(string.Join("\u001f", parts.Select(p => p?.ToString() ?? "\u0000"))).Append('\n');
        string Bits(double v) => BitConverter.DoubleToInt64Bits(v).ToString("X16");

        Line("totals", d.TotalRawFiles, d.TotalProteinGroups, d.TotalPeptides, d.IdentificationFilter, d.IsGeneMatrix, rowsFiltered);
        Line("runs", string.Join("|", d.RawFileNames));
        foreach (var (protein, row) in d.ProteinQuantMatrix)
            Line("quant", protein, string.Join("|", row.Select(kv => kv.Key + "=" + Bits(kv.Value))));
        foreach (var (protein, genes) in d.ProteinToGeneMap) Line("gene", protein, genes);
        Line("peptides", string.Join("|", d.AllPeptideSequences));
        foreach (var (run, n) in d.ProteinCountPerFile) Line("proteinCount", run, n);
        foreach (var (run, n) in d.PeptideCountPerFile) Line("peptideCount", run, n);
        foreach (var (run, v) in d.TotalIonCurrentPerFile) Line("tic", run, Bits(v));
        foreach (var (run, v) in d.TargetProteinRatioPerFile) Line("target", run, Bits(v));
        foreach (var (run, list) in d.ProteinsPerFile) Line("proteinsOf", run, string.Join("|", list));
        foreach (var (run, list) in d.PeptidesPerFile) Line("peptidesOf", run, string.Join("|", list));
        foreach (var (run, condition) in d.BiologicalConditionPerFile) Line("condition", run, condition);
        var groupMaps = d.PeptideProteinGroupsPerFile.Values.Select(g => g.Report).Distinct().ToList();
        foreach (var (run, map) in d.PeptideProteinGroupsPerFile) Line("groupsOf", run, groupMaps.IndexOf(map.Report));
        foreach (var map in groupMaps)
            foreach (var (peptide, groups) in map) Line("groups", peptide, string.Join("|", groups));
        // A run's own groups of the sequences the report identifies under two or more groups: none in a report without
        // such sequences, whose hash is then what it was before runs kept their own groups.
        foreach (var (run, map) in d.PeptideProteinGroupsPerFile)
            foreach (var (peptide, groups) in map.Own ?? new Dictionary<string, string[]>())
                Line("ownGroups", run, peptide, string.Join("|", groups));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(b.ToString())))[..16];
    }

    /// <summary>
    /// A DIA-NN-like report in <paramref name="rowGroups"/> row groups: runs written one after another, so most cross a
    /// row-group boundary, and run 3 written again at the end; one to three precursors per protein and run, a peptide
    /// shared by two protein groups, genes empty for some proteins, empty run and protein names on a few rows, and
    /// q-values that are not a number or too high on some rows.
    /// </summary>
    public static async Task<long> WriteReportAsync(string path, int runs, int proteins, int rowGroups, int seed, string runPrefix = "run")
    {
        var rng = new Random(seed);
        var rows = new List<(string Run, string Protein, string Ids, string Genes, string Peptide, double Quantity, float Q, float PgQ)>();
        void Run(int r)
        {
            string run = $"{runPrefix}{r:D3}";
            for (int p = 0; p < proteins; p++)
            {
                if (rng.NextDouble() > 0.85 - 0.6 * p / proteins) continue;
                int precursors = 1 + rng.Next(3);
                for (int k = 0; k < precursors; k++)
                {
                    string protein = p % 37 == 5 ? "" : $"P{p:D4}";
                    string peptide = p % 11 == 3 && k == 0 ? $"SHARED{p / 11:D3}K" : $"PEP{p:D4}{(char)('A' + k)}K";
                    string genes = p % 7 == 0 ? "" : p % 13 == 0 ? $"G{p:D4};G{p + 1:D4}" : $"G{p:D4}";
                    double quantity = Math.Pow(2, 12 + 8 * rng.NextDouble());
                    float q = rng.NextDouble() < 0.02 ? float.NaN : rng.NextDouble() < 0.05 ? 0.2f : 0.001f;
                    float pgQ = rng.NextDouble() < 0.03 ? 0.5f : 0.002f;
                    rows.Add((rng.NextDouble() < 0.002 ? "" : run, protein, protein, genes, peptide, quantity, q, pgQ));
                }
            }
        }
        for (int r = 0; r < runs; r++) Run(r);
        Run(3);

        var fields = new DataField[]
        {
            new DataField<string>("Run"), new DataField<string>("Protein.Group"), new DataField<string>("Protein.Ids"),
            new DataField<string>("Genes"), new DataField<string>(ColumnMapping.DefaultPeptideColumn),
            new DataField<double>(ColumnMapping.DefaultQuantityColumn), new DataField<float>("Q.Value"), new DataField<float>("PG.Q.Value"),
        };
        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(new ParquetSchema(fields), stream);
        int per = (rows.Count + rowGroups - 1) / rowGroups;
        for (int start = 0; start < rows.Count; start += per)
        {
            var part = rows.Skip(start).Take(per).ToList();
            using var group = writer.CreateRowGroup();
            await group.WriteAsync(fields[0], part.Select(x => x.Run).ToArray());
            await group.WriteAsync(fields[1], part.Select(x => x.Protein).ToArray());
            await group.WriteAsync(fields[2], part.Select(x => x.Ids).ToArray());
            await group.WriteAsync(fields[3], part.Select(x => x.Genes).ToArray());
            await group.WriteAsync(fields[4], part.Select(x => x.Peptide).ToArray());
            await group.WriteAsync(fields[5], new ReadOnlyMemory<double>(part.Select(x => x.Quantity).ToArray()));
            await group.WriteAsync(fields[6], new ReadOnlyMemory<float>(part.Select(x => x.Q).ToArray()));
            await group.WriteAsync(fields[7], new ReadOnlyMemory<float>(part.Select(x => x.PgQ).ToArray()));
        }
        return rows.Count;
    }

    private static async Task<(ProteomicsData Data, long Filtered)> LoadAsync(IReadOnlyList<string> paths)
    {
        var service = new ParquetDataService();
        var data = paths.Count == 1
            ? await service.LoadParquetFileAsync(paths[0], Mapping)
            : await service.LoadMultipleParquetFilesAsync(paths.ToList(), Mapping);
        return (data, service.RowsFilteredByQValue);
    }

    // Two reports: the first in 7 row groups, the second (its runs named apart) in 3.
    private static async Task<string[]> TwoReportsAsync(string folder)
    {
        string one = Path.Combine(folder, "one.parquet"), two = Path.Combine(folder, "two.parquet");
        await WriteReportAsync(one, 24, 300, 7, 11);
        await WriteReportAsync(two, 16, 260, 3, 12, "second");
        return [one, two];
    }

    [Theory]
    [InlineData(1, "FD0973357606CF69")]
    [InlineData(2, "33B8F80AAC437318")]
    public async Task ParsedReportsAreTheSameToTheBitAsBefore(int reports, string hashBefore)
    {
        // The hashes of these loads from the reading that took one row group, and one report, after another, run
        // before the change.
        using var scratch = TestData.Scratch("parse-same");
        var paths = await TwoReportsAsync(scratch.Path);
        var loaded = await LoadAsync(paths.Take(reports).ToList());
        Assert.Equal(hashBefore, ContentHash(loaded.Data, loaded.Filtered));
        Assert.True(loaded.Filtered > 0, "no row failed a q-value");
    }

    // Only against a hang: the read below takes about a second, and a passing run waits on nothing for long.
    private static readonly TimeSpan ReadCeiling = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task TheUiThreadStaysFreeWhileAReportIsRead()
    {
        // A window's thread starts the load while the read is held at its start (the service's test gate), on the thread
        // the read runs on. Three things are checked, each by the order of events and none by how long anything takes, so
        // load cannot fail them: the read runs on another thread; the window's thread has its task back while the read is
        // still held, so the call did not make it wait for the read; and once the read is let go, it ends while the
        // window's thread is blocked, so no part of it comes back to that thread.
        using var scratch = TestData.Scratch("parse-ui");
        string path = Path.Combine(scratch.Path, "big.parquet");
        long rows = await WriteReportAsync(path, 160, 2400, 1, 13);

        var load = await LoadOnWindowThreadAsync(path);
        output.WriteLine($"{rows:N0} rows; {load}");
        Assert.False(load.ReadOnCallingThread, "the read ran on the thread that asked for it");
        Assert.True(load.ReachedGate, "the read never started");
        Assert.True(load.TaskBackWhileHeld, "the thread that asked for the read got its task back only once the read had run: the call held it for the read");
        Assert.True(load.Ended, $"the read did not end in {ReadCeiling.TotalSeconds:0} s while the thread that asked for it was blocked: it needs that thread");
        Assert.Equal(160, load.Runs);
    }

    private sealed record WindowThreadLoad(bool ReadOnCallingThread, bool ReachedGate, bool TaskBackWhileHeld, bool Ended, long Milliseconds, int Runs);

    /// <summary>
    /// Loads <paramref name="path"/> from a window thread of its own (single-threaded apartment, with the dispatcher's
    /// synchronization context, as the main window's thread has). The read is held at the service's test gate until that
    /// thread has its task back and has seen the read reach the gate; then the thread blocks until the read ends. Each
    /// wait has <see cref="ReadCeiling"/>. The thread is not the shared test dispatcher, so a read that never ends holds
    /// no other test.
    /// </summary>
    private static Task<WindowThreadLoad> LoadOnWindowThreadAsync(string path)
    {
        var service = new ParquetDataService();
        var reached = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        int caller = 0;
        bool onCaller = false, passedGate = false;
        typeof(ParquetDataService).GetField("_beforeReadForTest", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, new Action(() =>
        {
            Volatile.Write(ref onCaller, Environment.CurrentManagedThreadId == Volatile.Read(ref caller));
            reached.Set();
            // On the calling thread the release could never come: that thread sets it only once the call has returned.
            if (!Volatile.Read(ref onCaller))
                release.Wait(ReadCeiling);
            Volatile.Write(ref passedGate, true);
        }));

        var done = new TaskCompletionSource<WindowThreadLoad>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                Volatile.Write(ref caller, Environment.CurrentManagedThreadId);
                var clock = Stopwatch.StartNew();
                Task<ProteomicsData> reading;
                bool reachedGate, taskBackWhileHeld;
                try
                {
                    reading = service.LoadParquetFileAsync(path, Mapping);
                    bool finishedAtReturn = reading.IsCompleted;
                    reachedGate = reached.Wait(ReadCeiling);
                    // Only this thread releases the gate, below, so a read already past it was let go by its own ceiling:
                    // the call had held this thread until then.
                    taskBackWhileHeld = reachedGate && !finishedAtReturn && !Volatile.Read(ref passedGate);
                }
                finally
                {
                    release.Set();
                }
                bool readOnCaller = Volatile.Read(ref onCaller);
                bool ended = !readOnCaller && ((IAsyncResult)reading).AsyncWaitHandle.WaitOne(ReadCeiling);
                done.SetResult(new WindowThreadLoad(readOnCaller, reachedGate, taskBackWhileHeld, ended, clock.ElapsedMilliseconds,
                    ended ? reading.Result.RawFileNames.Count : 0));
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// The generated 3,000 by 5,000 report (8.25 million rows in 30 row groups): its read time, and the hash the reading
    /// before the change gave. About a minute with the generation, opt-in.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task GeneratedReportParseTimeAndHash()
    {
        using var scratch = TestData.Scratch("parse-large");
        string folder = scratch.Path;
        await LargeProject.CreateAsync(folder);
        string report = Path.Combine(folder, "imports", "report.parquet");
        foreach (var round in new[] { "first", "second" })
        {
            var watch = Stopwatch.StartNew();
            var loaded = await new ParquetDataService().LoadParquetFileAsync(report, Mapping);
            string hash = ContentHash(loaded, 0);
            output.WriteLine($"generated report ({round} read): {watch.ElapsedMilliseconds} ms, {loaded.RawFileNames.Count} runs, hash {hash}");
            Assert.Equal("35DFABC072CF1FBB", hash);
        }
    }
}

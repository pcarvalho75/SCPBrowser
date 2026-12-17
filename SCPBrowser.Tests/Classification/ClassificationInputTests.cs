using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A stored or cached classification is served again only for the input it was made from: the runs, their values,
/// the reference and the pass's parameters. A call stored before calls carried a fingerprint is served as before.
/// </summary>
public sealed class ClassificationInputTests
{
    private const int Runs = 24, Genes = 60;
    private const string Computing = "Computing cell type predictions...";

    /// <summary>Records the messages a classification reports, so a test can tell a served result from a new pass.</summary>
    private sealed class Messages : IProgressReporter
    {
        public List<string> Reported { get; } = [];
        public void ReportMessage(string message) { lock (Reported) Reported.Add(message); }
        public void ReportProgress(string progressDetail) { }
        public bool Classified { get { lock (Reported) return Reported.Contains(Computing); } }
    }

    /// <summary>A copy of <paramref name="data"/> whose values and runs are its own, so a change to it leaves the original as it was.</summary>
    private static ProteomicsData Copy(ProteomicsData data, Func<string, string>? rename = null)
    {
        rename ??= run => run;
        var copy = new ProteomicsData();
        foreach (var run in data.RawFileNames)
        {
            copy.RawFileNames.Add(rename(run));
            copy.BiologicalConditionPerFile[rename(run)] = data.BiologicalConditionPerFile[run];
        }
        foreach (var (protein, perRun) in data.ProteinQuantMatrix)
            copy.ProteinQuantMatrix[protein] = perRun.ToDictionary(kv => rename(kv.Key), kv => kv.Value);
        foreach (var (protein, gene) in data.ProteinToGeneMap)
            copy.ProteinToGeneMap[protein] = gene;
        copy.TotalRawFiles = copy.RawFileNames.Count;
        return copy;
    }

    private static string? StoredFingerprint(string path, string run)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT c.input_fingerprint FROM raw_file_cell_type_classifications c
                                JOIN raw_files r ON r.raw_file_id = c.raw_file_id WHERE r.raw_file_name = @run";
        command.Parameters.AddWithValue("@run", run);
        return command.ExecuteScalar() as string;
    }

    private static async Task<(bool Classified, Dictionary<string, CellTypePredictionResult> Labels)> ClassifyAsync(
        string path, ProteomicsData data, CellTypeClassificationManager? manager = null,
        Dictionary<string, HashSet<string>>? keyMarkers = null, IEnumerable<string>? loadedRuns = null, bool force = false)
    {
        if (manager == null)
        {
            manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
        }
        var messages = new Messages();
        var labels = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, messages, keyMarkers,
            forceRecompute: force, loadedRuns: loadedRuns);
        SqlitePools.Release(path);
        return (messages.Classified, labels);
    }

    [Fact]
    public async Task EveryStoredCallCarriesItsFingerprintAndTheSameInputIsServed()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");

        Assert.All(all.RawFileNames, run => Assert.Matches("^[0-9A-F]{32}$", StoredFingerprint(path, run)!));
        var (classified, labels) = await ClassifyAsync(path, Copy(all));
        Assert.False(classified, "the same input was classified again instead of served");
        Assert.Equal(Runs, labels.Count);
    }

    [Fact]
    public async Task AValueChangedInASourceIsNotServedTheStoredLabels()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        string run = all.RawFileNames[5], other = all.RawFileNames[6];
        string before = StoredFingerprint(path, run)!, otherBefore = StoredFingerprint(path, other)!;
        var changed = Copy(all);
        changed.ProteinQuantMatrix["P0003"][run] *= 1.5;

        var (classified, _) = await ClassifyAsync(path, changed);

        Assert.True(classified, "the stored labels were served for changed values");
        Assert.NotEqual(before, StoredFingerprint(path, run));
        Assert.Equal(otherBefore, StoredFingerprint(path, other));   // a run whose input is unchanged keeps its fingerprint
    }

    [Fact]
    public async Task ARunRenamedWithTheSameCountIsNotServedTheStoredLabels()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        string renamed = all.RawFileNames[^1];
        var data = Copy(all, run => run == renamed ? "run99" : run);
        Assert.Equal(Runs, data.RawFileNames.Count);

        var (classified, labels) = await ClassifyAsync(path, data);

        Assert.True(classified, "the stored labels were served for a renamed run");
        Assert.Contains("run99", labels.Keys);
    }

    [Fact]
    public async Task OtherParametersAreNotServedTheStoredLabels()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        var markers = new Dictionary<string, HashSet<string>> { ["A"] = [TestProjects.Gene(1)] };

        var (classified, _) = await ClassifyAsync(path, Copy(all), keyMarkers: markers);

        Assert.True(classified, "labels made without key markers were served for a pass with them");
    }

    /// <summary>
    /// One partial pass while half the files are missing keeps the other half's labels, made with the earlier settings.
    /// When the files are back, the full set has a label for every run but from two sets of parameters: it is classified
    /// again, not served, and afterwards every label carries one set.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LabelsOfTwoPassesWithOtherSettingsAreNotServedTogetherWhenTheFilesReturn(bool initialCallsAreLegacy)
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        if (initialCallsAreLegacy)
            MakeLegacy(path);
        var half = all.RawFileNames.Take(Runs / 2).ToList();
        var markers = new Dictionary<string, HashSet<string>> { ["A"] = [TestProjects.Gene(1)] };
        var halfData = Copy(all);
        halfData.RawFileNames.RemoveAll(run => !half.Contains(run));
        halfData.TotalRawFiles = half.Count;
        await ClassifyAsync(path, halfData, keyMarkers: markers, loadedRuns: half, force: true);
        Assert.Equal(2, Parameters(path).Count);

        var (classified, _) = await ClassifyAsync(path, Copy(all), keyMarkers: markers, loadedRuns: all.RawFileNames);

        Assert.True(classified, "labels of two passes with other settings were served together");
        Assert.Single(Parameters(path));
    }

    [Fact]
    public async Task ACallStoredBeforeCallsCarriedAFingerprintIsServedAsBefore()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        MakeLegacy(path);

        var (classified, labels) = await ClassifyAsync(path, Copy(all));

        Assert.False(classified, "a project stored before fingerprints was classified again");
        Assert.Equal(Runs, labels.Count);
    }

    private static void MakeLegacy(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE raw_file_cell_type_classifications SET input_fingerprint = NULL";
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheMemoryCacheServesOnlyTheDataAndParametersItWasMadeFrom(bool changeInPlace)
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var first = await ClassifyAsync(path, all, manager);
        var again = await ClassifyAsync(path, all, manager);
        var changed = changeInPlace ? all : Copy(all);
        changed.ProteinQuantMatrix["P0003"][all.RawFileNames[0]] *= 1.5;
        var afterChange = await ClassifyAsync(path, changed, manager);

        Assert.Same(first.Labels, again.Labels);
        Assert.True(afterChange.Classified, "the cached labels were served for changed values");
    }

    [Fact]
    public void TheFingerprintFollowsEachPartOfTheInput()
    {
        var data = TestProjects.GeneData(4, Genes);
        var reference = TestProjects.Reference(Enumerable.Range(0, Genes).Select(TestProjects.Gene).ToList());
        string digest = ClassificationInputs.ReferenceDigest(reference);
        string Of(ProteomicsData d, string parameters = "p", string? referenceDigest = null) =>
            ClassificationInputs.RunFingerprints(d, ["run00"], parameters, referenceDigest ?? digest)["run00"];
        string baseline = Of(data);

        Assert.Equal(baseline, Of(Copy(data)));
        Assert.NotEqual(baseline, Of(data, parameters: "q"));
        var changed = Copy(data);
        changed.ProteinQuantMatrix["P0000"]["run00"] += 1;
        Assert.NotEqual(baseline, Of(changed));
        var otherReference = TestProjects.Reference(Enumerable.Range(0, Genes).Select(TestProjects.Gene).ToList());
        otherReference.CellTypeProfiles["A"].MedianExpression[TestProjects.Gene(0)] += 1;
        Assert.NotEqual(digest, ClassificationInputs.ReferenceDigest(otherReference));
        Assert.NotEqual(baseline, Of(data, referenceDigest: ClassificationInputs.ReferenceDigest(otherReference)));
        Assert.Equal(ClassificationInputs.ReferenceDigest(reference), digest);
    }

    /// <summary>Holds a lookup at its first step, after it has taken the reference and the method it checks against.</summary>
    private sealed class PausingReporter : IProgressReporter
    {
        public ManualResetEventSlim Reached { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public void ReportMessage(string message)
        {
            if (!message.StartsWith("Checking for existing", StringComparison.Ordinal)) return;
            Reached.Set();
            Release.Wait(TimeSpan.FromMinutes(5));
        }
        public void ReportProgress(string progressDetail) { }
    }

    /// <summary>
    /// A lookup of stored calls overtaken, while it reads them, by a reload of the reference or a switch of method:
    /// it ends as overtaken, returns nothing and leaves nothing in the cache the reload or the switch emptied.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALookupOvertakenByAReferenceReloadOrAMethodSwitchServesAndCachesNothing(bool reload)
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var pause = new PausingReporter();

        var lookup = Task.Run(() => manager.GetOrComputePredictionsAsync(all, path, importId: 1, pause));
        try
        {
            Assert.True(pause.Reached.Wait(TimeSpan.FromMinutes(5)), "the lookup never started");
            if (reload)
                await manager.LoadDatabaseAsync(path);
            else
                manager.SetClassificationMethod(ClassifierMethods.QScore);
        }
        finally
        {
            pause.Release.Set();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        SqlitePools.Release(path);
        Assert.False(manager.HasPredictions);
    }

    /// <summary>
    /// Stored marker labels are taken as made from the panels' current input only when they were: switching a class off
    /// makes them stale, classifying again makes them current, and labels stored before marker calls carried a
    /// fingerprint are taken as before.
    /// </summary>
    [Fact]
    public async Task StoredMarkerLabelsMatchOnlyThePanelsTheyWereMadeWith()
    {
        string path = await ClassificationReplacementTests.MarkerProjectAsync();
        var markers = new MarkerClassificationService(path);
        await markers.ClassifyAndStoreAsync();
        Assert.True(await markers.StoredLabelsMatchCurrentInputAsync());

        await markers.SetClassEnabledAsync("Alpha", false);
        Assert.False(await markers.StoredLabelsMatchCurrentInputAsync());

        await markers.ClassifyAndStoreAsync();
        Assert.True(await markers.StoredLabelsMatchCurrentInputAsync());

        await markers.SetClassEnabledAsync("Alpha", true);
        MakeLegacy(path);
        Assert.True(await markers.StoredLabelsMatchCurrentInputAsync());
        SqlitePools.Release(path);
    }

    private static List<string> Parameters(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT IFNULL(parameters, '') FROM raw_file_cell_type_classifications";
        var values = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) values.Add(reader.GetString(0));
        return values;
    }
}

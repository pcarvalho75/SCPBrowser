using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A stored call is shown as it is and says when it was made from another input than the project's now: the run's values, the
/// reference, the pass's parameters or, for a call older than fingerprints, what the program has changed since. Only a pass
/// the user asks for replaces it; runs that have no call get one beside calls made as now.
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
    public async Task AValueChangedInASourceIsNamedOnItsRunAlone()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        string run = all.RawFileNames[5], other = all.RawFileNames[6];
        string before = StoredFingerprint(path, run)!, otherBefore = StoredFingerprint(path, other)!;
        var stored = MissingImportLabelTests.StoredRows(path);
        var changed = Copy(all);
        changed.ProteinQuantMatrix["P0003"][run] *= 1.5;

        var (classified, labels) = await ClassifyAsync(path, changed);

        Assert.False(classified);
        Assert.Equal(stored, MissingImportLabelTests.StoredRows(path));
        Assert.Equal("1 cell type call was made from other protein values, or another reference, than the project has now; Reclassify All Cells updates it",
            ClassifierMethods.StoredCallsNote(labels.Values));
        Assert.NotNull(labels[run].MadeOtherwise);

        await ClassifyAsync(path, changed, force: true);
        Assert.NotEqual(before, StoredFingerprint(path, run));
        Assert.Equal(otherBefore, StoredFingerprint(path, other));   // a run whose input is unchanged keeps its fingerprint
    }

    [Fact]
    public async Task ARunWithoutACallGetsOneBesideTheStoredOnes()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        string added = all.RawFileNames[^1];
        Execute(path, $"DELETE FROM raw_file_cell_type_classifications WHERE raw_file_id = (SELECT raw_file_id FROM raw_files WHERE raw_file_name = '{added}')");
        var stored = MissingImportLabelTests.StoredRows(path);

        // An open leaves it without a call; an import, which the user made, does not.
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var opened = await manager.GetOrComputePredictionsAsync(Copy(all), path, importId: 1, storedOnly: true);
        Assert.Equal((Runs - 1, stored.Count), (opened.Count, MissingImportLabelTests.StoredRows(path).Count));

        var (classified, labels) = await ClassifyAsync(path, Copy(all));
        Assert.True(classified);
        Assert.Equal(Runs, labels.Count);
        var after = MissingImportLabelTests.StoredRows(path);
        Assert.Equal(Runs, after.Count);
        Assert.All(stored, row => Assert.Equal(row.Value, after[row.Key]));
        Assert.Empty(await new EarlierCallsService(path).ListAsync());
        SqlitePools.Release(path);
    }

    /// <summary>The new runs are not classified beside calls a pass would make otherwise: the project would hold two kinds.</summary>
    [Fact]
    public async Task ARunWithoutACallStaysWithoutOneBesideCallsMadeOtherwise()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        Execute(path, $"DELETE FROM raw_file_cell_type_classifications WHERE raw_file_id = (SELECT raw_file_id FROM raw_files WHERE raw_file_name = '{all.RawFileNames[^1]}')");
        var markers = new Dictionary<string, HashSet<string>> { ["A"] = [TestProjects.Gene(1)] };

        var (classified, labels) = await ClassifyAsync(path, Copy(all), keyMarkers: markers);

        Assert.False(classified);
        Assert.Equal(Runs - 1, labels.Count);
        Assert.StartsWith($"{Runs - 1} cell type calls were made with other key markers than the project has now; Reclassify All Cells updates them  |  " +
                          "1 cell is not classified; Reclassify All Cells classifies it", ClassifierMethods.StoredCallsNote(labels.Values, 1));
    }

    [Fact]
    public async Task OtherParametersAreNamed()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);

        var labels = await manager.GetOrComputePredictionsAsync(Copy(all), path, importId: 1,
            keyMarkers: new() { ["A"] = [TestProjects.Gene(1)] }, priorWeights: new() { ["A"] = 0.5 }, excludedCellTypes: ["B"]);

        Assert.Equal(["with other key markers, prior weights and excluded cell types than the project has now"], labels.Values.Select(l => l.MadeOtherwise).Distinct());
    }

    /// <summary>
    /// One partial pass while half the files are missing keeps the other half's labels, made with the earlier settings.
    /// When the files are back, every run has a label but half of them another set of parameters: those say so, and a pass the
    /// user asks for gives every label one set.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LabelsOfTwoPassesWithOtherSettingsAreToldApartWhenTheFilesReturn(bool initialCallsAreLegacy)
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

        var (classified, labels) = await ClassifyAsync(path, Copy(all), keyMarkers: markers, loadedRuns: all.RawFileNames);

        Assert.False(classified);
        Assert.Equal(2, Parameters(path).Count);
        // A call that carries no fingerprint says only what is certain: here nothing.
        Assert.Equal(initialCallsAreLegacy ? 0 : Runs / 2, labels.Values.Count(call => call.MadeOtherwise != null));

        await ClassifyAsync(path, Copy(all), keyMarkers: markers, loadedRuns: all.RawFileNames, force: true);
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
        Assert.All(labels.Values, call => Assert.Null(call.MadeOtherwise));

        // What the program changed since is certain where it applies: the contaminants, and for older calls the FDR limit.
        var db = new ProjectDatabaseService(path);
        await db.EnsureProteinContaminantsTableExistsAsync();
        await db.SaveContaminantsAsync(["P0001", "P0002"]);
        labels = (await ClassifyAsync(path, Copy(all))).Labels;
        Assert.Equal($"{Runs} cell type calls were made before the program left the project's 2 contaminant protein groups out; Reclassify All Cells updates them",
            ClassifierMethods.StoredCallsNote(labels.Values));
        Execute(path, "UPDATE raw_file_cell_type_classifications SET classified_at = '2026-03-04T19:34:42.0000000Z'");
        labels = (await ClassifyAsync(path, Copy(all))).Labels;
        Assert.Equal(["before the program kept identifications to 1% FDR, read precursor quantities and left the project's 2 contaminant protein groups out"],
            labels.Values.Select(call => call.MadeOtherwise).Distinct());
    }

    private static void Execute(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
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
    public async Task TheMemoryCacheIsGivenOnlyForTheDataAndParametersItWasMadeFrom(bool changeInPlace)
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
        Assert.NotSame(first.Labels, afterChange.Labels);
        Assert.NotNull(afterChange.Labels[all.RawFileNames[0]].MadeOtherwise);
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

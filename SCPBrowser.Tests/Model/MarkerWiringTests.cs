using System.Globalization;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;
using static SCPBrowser.Tests.Model.MarkerEvidenceTests;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// Marker evidence wired into the Profile pass: the strength (Off, Normal, Strong) and direction (expected high or
/// low) the project stores for each key marker reach the classifier, each marker's line is kept with the result, stored
/// and restored at reopen, and the stored parameters of the pass name them.
/// </summary>
public class MarkerWiringTests(ITestOutputHelper output)
{
    private static Dictionary<string, Dictionary<string, MarkerDeclaration>> Options(params MarkerDeclaration[] declared) =>
        declared.GroupBy(d => d.Class).ToDictionary(g => g.Key, g => g.ToDictionary(d => d.Gene, d => d, GeneNameUtility.Comparer));

    private static CellTypePredictionResult Predict(IClassifier classifier, Dictionary<string, HashSet<string>> markers) =>
        classifier.PredictCellType(Cell(mk: 5000, lo: 4000), markers, null, null);

    [Fact]
    public void TheStoredStrengthReachesTheProfileMethod()
    {
        var plain = new ProfileMethodClassifier(ToyReference());
        var markers = new Dictionary<string, HashSet<string>> { ["Beta"] = new(["LO"]) };

        var normal = Assert.Single(Predict(plain, markers).MarkerTerms!);
        var strong = Assert.Single(Predict(ClassifierMethods.WithMarkerOptions(plain, Options(new MarkerDeclaration("lo", "beta", Strength: MarkerStrength.Strong))), markers).MarkerTerms!);
        var off = Assert.Single(Predict(ClassifierMethods.WithMarkerOptions(plain, Options(new MarkerDeclaration("LO", "Beta", Strength: MarkerStrength.Off))), markers).MarkerTerms!);

        Assert.Equal(MarkerStrength.Normal, normal.Marker.Strength);
        Assert.Equal(MarkerStrength.Strong, strong.Marker.Strength);
        Assert.Equal(MarkerOutcome.Counted, strong.Outcome);
        Assert.Equal(2 * normal.Contribution, strong.Contribution, 12);
        Assert.Equal(MarkerOutcome.Off, off.Outcome);
        Assert.Equal(0.0, off.Contribution);
    }

    [Fact]
    public void TheStoredDirectionReachesTheProfileMethod()
    {
        var plain = new ProfileMethodClassifier(ToyReference());
        var markers = new Dictionary<string, HashSet<string>> { ["Alpha"] = new(["LO"]) };   // LO is low in Alpha

        var expectedLow = Assert.Single(Predict(ClassifierMethods.WithMarkerOptions(plain, Options(new MarkerDeclaration("LO", "Alpha", MarkerDirection.Low))), markers).MarkerTerms!);
        var expectedHigh = Assert.Single(Predict(plain, markers).MarkerTerms!);

        Assert.Equal(MarkerDirection.Low, expectedLow.Marker.Direction);
        Assert.Equal(MarkerOutcome.Counted, expectedLow.Outcome);
        Assert.Equal(MarkerOutcome.ReferenceDisagrees, expectedHigh.Outcome);   // as high it contradicts the reference
    }

    /// <summary>A pass is bound to the options as they were: a change made to them afterwards does not reach it.</summary>
    [Fact]
    public void ABoundClassifierKeepsTheOptionsItWasGiven()
    {
        var plain = new ProfileMethodClassifier(ToyReference());
        var markers = new Dictionary<string, HashSet<string>> { ["Beta"] = new(["LO"]) };
        var options = Options(new MarkerDeclaration("LO", "Beta", Strength: MarkerStrength.Strong));
        var bound = ClassifierMethods.WithMarkerOptions(plain, options);

        options["Beta"]["LO"] = new MarkerDeclaration("LO", "Beta", Strength: MarkerStrength.Off);
        options["Alpha"] = new Dictionary<string, MarkerDeclaration>();

        Assert.Equal(MarkerStrength.Strong, Assert.Single(Predict(bound, markers).MarkerTerms!).Marker.Strength);
    }

    /// <summary>A result shown under another label (the confidence threshold's copy) keeps its marker lines.</summary>
    [Fact]
    public void ARelabelledResultKeepsItsMarkerLines()
    {
        var result = Predict(new ProfileMethodClassifier(ToyReference()), new Dictionary<string, HashSet<string>> { ["Beta"] = new(["LO"]) });

        var copy = ConfidenceThresholdView.Relabelled(result, ConfidenceThresholdView.Undetermined);

        Assert.Same(result.MarkerTerms, copy.MarkerTerms);
        Assert.Single(copy.MarkerTerms!);
    }

    [Fact]
    public void OnlyAProfileClassifierIsBoundAndNoMarkersMeansNoLines()
    {
        var reference = ToyReference();
        var options = Options(new MarkerDeclaration("LO", "Beta", Strength: MarkerStrength.Strong));
        var qscore = ClassifierMethods.Create("Quantitative", reference);
        var profile = ClassifierMethods.Create("Profile", reference);

        Assert.Same(qscore, ClassifierMethods.WithMarkerOptions(qscore, options));
        Assert.Same(profile, ClassifierMethods.WithMarkerOptions(profile, null));
        Assert.NotSame(profile, ClassifierMethods.WithMarkerOptions(profile, options));
        Assert.Null(Predict(profile, null).MarkerTerms);
        Assert.Null(Predict(qscore, new Dictionary<string, HashSet<string>> { ["Beta"] = new(["LO"]) }).MarkerTerms);
    }

    /// <summary>
    /// Through the manager: a Profile classification with a key marker set Strong and expected low keeps each run's
    /// marker line, stores it and the stored parameters name the marker's strength and direction; the reopened project
    /// (no recomputation) gives every line back as it was.
    /// </summary>
    [Fact]
    public async Task EachMarkersLineIsStoredWithTheResultAndRestored()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 100, seed: 101);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        string gene = TestProjects.Gene(0), other = TestProjects.Gene(1);   // gene 0 belongs to C0, gene 1 to C1
        var markers = new Dictionary<string, HashSet<string>> { ["C0"] = new([gene]), ["C1"] = new([other]) };
        var options = Options(new MarkerDeclaration(gene, "C0", MarkerDirection.High, MarkerStrength.Strong));

        var classified = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            return await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, forceRecompute: true, markerOptions: options);
        });
        Assert.All(classified.Values, p =>
        {
            Assert.Equal(2, p.MarkerTerms!.Count);
            Assert.Equal(MarkerStrength.Strong, p.MarkerTerms.Single(t => t.Marker.Gene == gene).Marker.Strength);
            Assert.Equal(MarkerStrength.Normal, p.MarkerTerms.Single(t => t.Marker.Gene == other).Marker.Strength);
        });

        string parameters;
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT parameters FROM raw_file_cell_type_classifications LIMIT 1";
            parameters = (string)(await command.ExecuteScalarAsync())!;
        }
        SqlitePools.Release(path);
        output.WriteLine(parameters);
        Assert.Contains($"\"{gene}\":\"Strong High\"", parameters);
        Assert.Contains($"\"{other}\":\"Normal High\"", parameters);
        Assert.Contains("\"second_look\"", parameters);

        var reopened = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            return await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, markerOptions: options);
        });
        SqlitePools.Release(path);
        foreach (var (run, before) in classified)
            Assert.Equal(before.MarkerTerms!, reopened[run].MarkerTerms!);
    }

    /// <summary>
    /// The Profile method applies no prior weights, so changing one leaves its stored parameters, and with them its stored
    /// calls, as they are; for a method that applies them the parameters change.
    /// </summary>
    [Fact]
    public void APriorWeightIsPartOfTheParametersOnlyWhereItIsApplied()
    {
        var reference = ToyReference();
        var prior = new Dictionary<string, double> { ["Beta"] = 3 };
        string Parameters(string method, Dictionary<string, double>? priors) =>
            ClassificationParameters.ForProfileMethod(ClassifierMethods.Create(method, reference), reference, null, null, priors);

        Assert.Equal(Parameters("Profile", null), Parameters("Profile", prior));
        Assert.Contains("\"prior_weights\":{}", Parameters("Profile", prior));
        Assert.Contains("\"Beta\":3", Parameters("Quantitative", prior));
        Assert.Contains("\"Beta\":3", Parameters("Standard", prior));
    }

    /// <summary>
    /// A marker's stored outcome that this version does not know (a newer one wrote it) is read as unknown and said so
    /// in the ledger, not as a marker that counted.
    /// </summary>
    [Theory]
    [InlineData("SharedByBoth")]
    [InlineData("99")]
    public async Task AStoredOutcomeThisVersionDoesNotKnowIsNotReadAsCounted(string newer)
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 4, genes: 80, seed: 107);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = await TestProjects.CreateWithReferenceAsync(
            TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels)));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        var markers = new Dictionary<string, HashSet<string>> { ["C0"] = new([TestProjects.Gene(0)]) };
        await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, forceRecompute: true);
        });
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE {CellTypeClassificationService.MarkerTermsTable} SET outcome = @o";
            command.Parameters.AddWithValue("@o", newer);
            Assert.True(command.ExecuteNonQuery() > 0);
        }

        var stored = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);

        Assert.All(stored.Values, r => Assert.Equal(MarkerOutcome.Unknown, Assert.Single(r.MarkerTerms!).Outcome));
        string ledger = EvidenceLedger.For(stored.Values.First())!.OneLine();
        Assert.Contains("stored by a newer version, with an outcome this one does not know", ledger);
    }

    /// <summary>
    /// A cell for which only one class can be scored (here the other of a two-class reference is excluded) has no
    /// runner-up and no second look; its declared marker is still recorded, as not applied, with nothing contributed,
    /// stored with the result and read back after reopen, so the saved result says the marker was declared and not used.
    /// </summary>
    [Fact]
    public async Task AMarkerOfACellWithOneScoredClassIsStoredAsNotApplied()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 4, genes: 80, seed: 103);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        string gene = TestProjects.Gene(0);
        var markers = new Dictionary<string, HashSet<string>> { ["C0"] = new([gene]) };
        var options = Options(new MarkerDeclaration(gene, "C0", MarkerDirection.Low, MarkerStrength.Strong));
        var excluded = new HashSet<string>(["C1"]);

        var classified = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            return await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, forceRecompute: true,
                excludedCellTypes: excluded, markerOptions: options);
        });
        SqlitePools.Release(path);
        var reopened = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);

        Assert.Equal(data.RawFileNames.Count, reopened.Count);
        foreach (var (run, before) in classified)
        {
            Assert.Equal("C0", before.TopCellType);
            var term = Assert.Single(before.MarkerTerms!);
            Assert.Equal(MarkerOutcome.NotAppliedNoRunnerUp, term.Outcome);
            Assert.Equal(MarkerStrength.Strong, term.Marker.Strength);
            Assert.Equal(MarkerDirection.Low, term.Marker.Direction);
            Assert.Equal(0.0, term.Contribution);
            Assert.True(double.IsNaN(term.MarginShare));
            Assert.Equal(before.MarkerTerms!, reopened[run].MarkerTerms!);
        }
    }

    /// <summary>
    /// Every return of the Profile pass records the declared markers, in one place: no gene detected, genes detected
    /// but no class scored (every class excluded, or none sharing three genes), one class scored, and two or more. The
    /// stored and reopened cases are the tests beside this one; here the classifier alone on each path.
    /// </summary>
    [Fact]
    public void EveryReturnOfTheProfilePassRecordsTheDeclaredMarkers()
    {
        var markers = new Dictionary<string, HashSet<string>> { ["Alpha"] = new(["LO"]), ["Beta"] = new(["MK"]) };
        var profile = new ProfileMethodClassifier(ToyReference());
        var cell = Cell(mk: 5000, lo: 4000);

        void NotApplied(CellTypePredictionResult result)
        {
            Assert.Equal(2, result.MarkerTerms!.Count);
            Assert.All(result.MarkerTerms!, t => Assert.Equal(MarkerOutcome.NotAppliedNoRunnerUp, t.Outcome));
            Assert.All(result.MarkerTerms!, t => Assert.Equal(0.0, t.Contribution));
        }

        NotApplied(profile.PredictCellType(null, markers, null, null));                                                // no gene detected
        NotApplied(profile.PredictCellType(new Dictionary<string, double> { ["MK"] = 5000, ["LO"] = 4000 }, markers, null, null));   // under three shared genes
        var none = profile.PredictCellType(cell, markers, new HashSet<string>(["Alpha", "Beta", "Gamma"]), null);   // every class excluded
        Assert.Null(none.TopCellType);
        NotApplied(none);
        var one = profile.PredictCellType(cell, markers, new HashSet<string>(["Beta", "Gamma"]), null);             // one class scored
        Assert.Equal("Alpha", one.TopCellType);
        NotApplied(one);
        var two = profile.PredictCellType(cell, markers, null, null);                                               // two or more
        Assert.Equal(2, two.MarkerTerms!.Count);
        Assert.DoesNotContain(two.MarkerTerms!, t => t.Outcome == MarkerOutcome.NotAppliedNoRunnerUp);
    }

    /// <summary>
    /// A cell that detects no gene (its run's values all zero) has no call and no class scored; its declared marker is
    /// still recorded, as not applied, with nothing contributed, stored with the result and read back after reopen. The
    /// cells beside it, two classes scored, keep their second-look lines the same way, so every return of the Profile
    /// pass records the declared markers (one class scored: the test above).
    /// </summary>
    [Fact]
    public async Task AMarkerOfACellWithNoDetectedGeneIsStoredAsNotApplied()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 4, genes: 80, seed: 107);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        const string empty = "C0_cell99";
        data.RawFileNames.Add(empty);
        data.TotalRawFiles = data.RawFileNames.Count;
        foreach (var perRun in data.ProteinQuantMatrix.Values) perRun[empty] = 0.0;   // quantified, never detected
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        string gene = TestProjects.Gene(0);
        var markers = new Dictionary<string, HashSet<string>> { ["C0"] = new([gene]) };
        var options = Options(new MarkerDeclaration(gene, "C0", MarkerDirection.Low, MarkerStrength.Strong));

        var classified = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            return await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, forceRecompute: true,
                markerOptions: options);
        });
        SqlitePools.Release(path);
        var reopened = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);

        var none = classified[empty];
        Assert.Null(none.TopCellType);
        var term = Assert.Single(none.MarkerTerms!);
        Assert.Equal(MarkerOutcome.NotAppliedNoRunnerUp, term.Outcome);
        Assert.Equal(MarkerStrength.Strong, term.Marker.Strength);
        Assert.Equal(MarkerDirection.Low, term.Marker.Direction);
        Assert.Equal(0.0, term.Contribution);
        Assert.True(double.IsNaN(term.MarginShare));
        Assert.Equal(data.RawFileNames.Count, reopened.Count);
        foreach (var (run, before) in classified)
        {
            Assert.Single(before.MarkerTerms!);
            Assert.Equal(before.MarkerTerms!, reopened[run].MarkerTerms!);
        }
        Assert.All(classified.Where(kv => kv.Key != empty), kv => Assert.NotEqual(MarkerOutcome.NotAppliedNoRunnerUp, kv.Value.MarkerTerms![0].Outcome));

        // The classifier alone, given nothing at all, records the marker the same way.
        var profile = ClassifierMethods.WithMarkerOptions(new ProfileMethodClassifier(reference), options);
        Assert.Equal(MarkerOutcome.NotAppliedNoRunnerUp, Assert.Single(profile.PredictCellType(null, markers, null, null).MarkerTerms!).Outcome);
    }

    /// <summary>
    /// GroundTruth2, 1 reference cell per class, the benchmark's 200 draws (seed 42), as M11 measures it: VIM declared for
    /// R67 (Normal and Strong) and VIM wrongly declared for HepG2, against the profile alone. R67 and H1975 cells reach
    /// 98.4% with VIM for R67; all classes do not fall below the profile alone; the wrong declaration costs under 1 point.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void OnGroundTruth2VimForR67HelpsAndVimForHepG2CostsUnderOnePoint()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value))
                                                     .Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value)).ToList();
        var settings = new (string name, Dictionary<string, HashSet<string>>? markers, Dictionary<string, Dictionary<string, MarkerDeclaration>>? options)[]
        {
            ("profile alone", null, null),
            ("VIM for R67, Normal", new() { ["R67"] = new(["VIM"]) }, null),
            ("VIM for R67, Strong", new() { ["R67"] = new(["VIM"]) }, Options(new MarkerDeclaration("VIM", "R67", Strength: MarkerStrength.Strong))),
            ("VIM for HepG2, Normal (wrong)", new() { ["HepG2"] = new(["VIM"]) }, null),
        };
        const int draws = 200;
        var tallies = new int[settings.Length, 4];   // right, total, right in R67 and H1975, total in R67 and H1975
        Parallel.For(0, draws, rep =>
        {
            var rng = new Random(42 * 31 + 1 * 7 + rep);
            var train = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cls in labels.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
                foreach (string run in cls.Select(kv => kv.Key).OrderBy(_ => rng.Next()).ToList().Take(1))
                    train[run] = cls.Key;
            var plain = new ProfileMethodClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, train)));
            var counts = new int[settings.Length, 4];
            foreach (var (run, truth) in labels.Where(kv => !train.ContainsKey(kv.Key)))
            {
                var cell = CellTypeClassificationManager.ExtractProteinAbundances(data, run);
                bool pair = truth is "R67" or "H1975";
                for (int s = 0; s < settings.Length; s++)
                {
                    var call = ClassifierMethods.WithMarkerOptions(plain, settings[s].options).PredictCellType(cell, settings[s].markers, null, null).TopCellType;
                    counts[s, 1]++; if (call == truth) counts[s, 0]++;
                    if (pair) { counts[s, 3]++; if (call == truth) counts[s, 2]++; }
                }
            }
            lock (tallies)
                for (int s = 0; s < settings.Length; s++)
                    for (int k = 0; k < 4; k++) tallies[s, k] += counts[s, k];
        });

        double All(int s) => 100.0 * tallies[s, 0] / tallies[s, 1];
        double Pair(int s) => 100.0 * tallies[s, 2] / tallies[s, 3];
        for (int s = 0; s < settings.Length; s++)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{settings[s].name,-32} all {All(s):F2}%  R67 and H1975 {Pair(s):F2}%"));
        Assert.True(Pair(1) >= 98.4, $"R67 and H1975 {Pair(1):F2}%");
        Assert.True(All(1) >= All(0), $"all classes {All(1):F2}% against {All(0):F2}% for the profile alone");
        Assert.True(Math.Abs(All(3) - All(0)) < 1.0, $"VIM for HepG2 moves all classes by {All(3) - All(0):F2} points");
    }
}

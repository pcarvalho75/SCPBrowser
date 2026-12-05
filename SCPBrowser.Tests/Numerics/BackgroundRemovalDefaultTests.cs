using System.Globalization;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The negative-control background rule a project starts with, and the line every export and the Explorer header
/// print about it. A new project removes a measurement only when its protein is frequent in the blanks AND the
/// measurement is below twice the protein's highest blank level; a project saved without negative-control settings
/// keeps the frequency rule alone.
/// </summary>
public class BackgroundRemovalDefaultTests
{
    private static async Task<string> NewProjectAsync()
    {
        string path = Path.Combine(TestData.NewScratchFolder("negctrl"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("negative controls", "");
        SqlitePools.Release(path);
        return path;
    }

    [Fact]
    public async Task NewProjectStartsWithFrequentAndBelowBlankLevelRule()
    {
        string path = await NewProjectAsync();
        var settings = await NegativeControlSettings.LoadAsync(new ProjectDatabaseService(path));
        SqlitePools.Release(path);

        Assert.True(settings.UseFrequency);
        Assert.Equal(0.5, settings.MinFraction);
        Assert.True(settings.UseIntensity);
        Assert.Equal(2.0, settings.IntensityFactor);
        Assert.Equal(BlankLevelStatistic.Max, settings.BlankLevel);
        Assert.True(settings.RequireBothRules);
        // Marking blanks alone still changes nothing: the user switches removal on.
        Assert.False(settings.RemovalEnabled);
        Assert.Empty(settings.Conditions);
    }

    [Fact]
    public async Task ProjectWithoutSavedSettingsKeepsFrequencyRuleAlone()
    {
        // A project written before the new default has no negative-control settings saved.
        string path = Path.Combine(TestData.NewScratchFolder("negctrl-old"), "project.db");
        await new ProjectDatabaseService(path).CreateSchemaOnlyAsync();
        await AssertStoredRuleRemovesAsBeforeAsync(path);
    }

    [DataFact]
    public async Task GroundTruth2ProjectKeepsFrequencyRuleAlone()
    {
        string copy = Path.Combine(TestData.NewScratchFolder("negctrl-gt2"), "project.db");
        File.Copy(TestData.RequireFile("groundtruth2", "project.db"), copy);
        await AssertStoredRuleRemovesAsBeforeAsync(copy);
    }

    // What the frequency rule alone removes from TwoBlanksThreeCells: every blank protein from every cell that has it.
    private static readonly Dictionary<string, string[]> FrequencyRuleRemoves = new()
    {
        ["high"] = new[] { "P_BOTH", "P_ONE" },
        ["low"] = new[] { "P_BOTH", "P_ONE" },
        ["mid"] = new[] { "P_BOTH" },
    };

    // A stored project with no saved negative-control settings loads the frequency rule alone; once the user marks the
    // blanks and switches removal on (the Conditions tab saves the settings), the load removes what it removed before.
    private static async Task AssertStoredRuleRemovesAsBeforeAsync(string path)
    {
        var db = new ProjectDatabaseService(path);
        var loaded = await NegativeControlSettings.LoadAsync(db);
        Assert.True(loaded.UseFrequency);
        Assert.Equal(0.5, loaded.MinFraction);
        Assert.False(loaded.UseIntensity);
        Assert.False(loaded.RequireBothRules);

        await Switched(loaded).SaveAsync(db);
        var applied = await NegativeControlSettings.LoadAsync(db);
        SqlitePools.Release(path);
        Assert.False(applied.UseIntensity);
        Assert.False(applied.RequireBothRules);

        var data = TwoBlanksThreeCells();
        var result = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, applied, null, null));
        Assert.Equal(FrequencyRuleRemoves.Keys.OrderBy(k => k), result.RemovedProteinsPerRun.Keys.OrderBy(k => k));
        foreach (var (run, proteins) in FrequencyRuleRemoves)
            Assert.Equal(proteins.OrderBy(p => p), result.RemovedProteinsPerRun[run].OrderBy(p => p));
        Assert.Equal(5, result.MeasurementsRemovedByFrequency);
        Assert.Equal(0, result.MeasurementsRemovedByIntensity);
    }

    [Fact]
    public async Task ConditionsTabShowsTheRuleTheProjectStartsWith()
    {
        string newProject = await NewProjectAsync();
        string oldProject = Path.Combine(TestData.NewScratchFolder("negctrl-old-tab"), "project.db");
        await new ProjectDatabaseService(oldProject).CreateSchemaOnlyAsync();
        SqlitePools.Release(newProject, oldProject);

        var (newRule, oldRule) = await Sta.RunAsync(async () =>
        {
            async Task<(bool? frequency, bool? intensity, bool? both, bool? either, string factor)> Shown(string path)
            {
                var control = new ConditionsBrowserControl();
                await control.LoadDataAsync(path);
                return (((CheckBox)control.FindName("FrequencyCheckBox")).IsChecked,
                        ((CheckBox)control.FindName("IntensityCheckBox")).IsChecked,
                        ((RadioButton)control.FindName("BothRulesRadio")).IsChecked,
                        ((RadioButton)control.FindName("EitherRuleRadio")).IsChecked,
                        ((TextBox)control.FindName("IntensityFactorBox")).Text);
            }
            return (await Shown(newProject), await Shown(oldProject));
        });
        SqlitePools.Release(newProject, oldProject);

        Assert.True(newRule.frequency);
        Assert.True(newRule.intensity);
        Assert.True(newRule.both);
        Assert.False(newRule.either);
        Assert.Equal(2.0.ToString("0.##", CultureInfo.CurrentCulture), newRule.factor);

        Assert.True(oldRule.frequency);
        Assert.False(oldRule.intensity);
        Assert.False(oldRule.both);
        Assert.True(oldRule.either);
    }

    // Two blanks and three cells. P_BOTH is in both blanks (level 100); P_ONE is in one blank (level 100);
    // P_CELL is in no blank. Cell "high" has P_BOTH at 10x the blank level, cell "low" at 1.5x.
    private static ProteomicsData TwoBlanksThreeCells()
    {
        var data = new ProteomicsData();
        var quant = new Dictionary<string, Dictionary<string, double>>
        {
            ["P_BOTH"] = new() { ["blank1"] = 100, ["blank2"] = 60, ["high"] = 1000, ["low"] = 150, ["mid"] = 250 },
            ["P_ONE"] = new() { ["blank1"] = 100, ["high"] = 120, ["low"] = 500 },
            ["P_CELL"] = new() { ["high"] = 50, ["low"] = 50, ["mid"] = 50 },
        };
        foreach (var (run, condition) in new[] { ("blank1", "Blank"), ("blank2", "Blank"), ("high", "Cell"), ("low", "Cell"), ("mid", "Cell") })
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = condition;
            var proteins = quant.Where(kv => kv.Value.ContainsKey(run)).Select(kv => kv.Key).ToArray();
            data.ProteinsPerFile[run] = proteins;
            data.ProteinCountPerFile[run] = proteins.Length;
        }
        foreach (var (protein, row) in quant)
            data.ProteinQuantMatrix[protein] = row;
        data.TotalRawFiles = data.RawFileNames.Count;
        return data;
    }

    private static NegativeControlSettings Switched(NegativeControlSettings settings)
    {
        settings.Conditions.Add("Blank");
        settings.RemovalEnabled = true;
        settings.PerPlate = false;
        return settings;
    }

    private static HashSet<string> Kept(BackgroundRemovalResult result, string run) =>
        new(result.Cleaned!.ProteinsPerFile[run], StringComparer.Ordinal);

    [Fact]
    public void NewDefaultKeepsACellFarAboveTheBlankLevel()
    {
        var data = TwoBlanksThreeCells();
        var plan = BackgroundRemovalService.BuildPlan(data, Switched(BackgroundRemovalService.NewProjectSettings()), null, null);
        var result = BackgroundRemovalService.Apply(data, plan);

        // P_BOTH: frequent (2 of 2 blanks), level max(100, 60) = 100. Kept where it reaches 2x the level.
        Assert.Contains("P_BOTH", Kept(result, "high"));   // 1000 >= 200
        Assert.DoesNotContain("P_BOTH", Kept(result, "low"));  // 150 < 200
        Assert.Contains("P_BOTH", Kept(result, "mid"));    // 250 >= 200
        // P_ONE: frequent (1 of 2 is 50%), level 100.
        Assert.DoesNotContain("P_ONE", Kept(result, "high")); // 120 < 200
        Assert.Contains("P_ONE", Kept(result, "low"));        // 500 >= 200
        // A protein no blank detects is never background.
        Assert.All(new[] { "high", "low", "mid" }, run => Assert.Contains("P_CELL", Kept(result, run)));
        Assert.Equal(2, result.MeasurementsRemovedByFrequency + result.MeasurementsRemovedByIntensity);
        Assert.Equal(8, result.MeasurementsTotal);

        // The stored projects' rule (frequency alone) removes every blank protein from every cell.
        var legacy = BackgroundRemovalService.Apply(data,
            BackgroundRemovalService.BuildPlan(data, Switched(new NegativeControlSettings()), null, null));
        Assert.All(new[] { "high", "low", "mid" }, run =>
        {
            Assert.DoesNotContain("P_BOTH", Kept(legacy, run));
            Assert.DoesNotContain("P_ONE", Kept(legacy, run));
        });
        Assert.Equal(5, legacy.MeasurementsRemovedByFrequency);
    }

    // Many cells sharing two blank proteins, so the removed and total counts pass a thousand.
    private static ProteomicsData ManyCells(int cells)
    {
        var data = new ProteomicsData();
        var both = new Dictionary<string, double> { ["blank1"] = 100, ["blank2"] = 100 };
        var low = new Dictionary<string, double> { ["blank1"] = 100, ["blank2"] = 100 };
        void Add(string run, string condition, string[] proteins)
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = condition;
            data.ProteinsPerFile[run] = proteins;
            data.ProteinCountPerFile[run] = proteins.Length;
        }
        Add("blank1", "Blank", new[] { "P_HIGH", "P_LOW" });
        Add("blank2", "Blank", new[] { "P_HIGH", "P_LOW" });
        for (int i = 0; i < cells; i++)
        {
            string run = $"cell{i:D4}";
            Add(run, "Cell", new[] { "P_HIGH", "P_LOW" });
            both[run] = 5000;   // far above 2x the blank level: kept
            low[run] = 120;     // below 2x the blank level: removed
        }
        data.ProteinQuantMatrix["P_HIGH"] = both;
        data.ProteinQuantMatrix["P_LOW"] = low;
        data.TotalRawFiles = data.RawFileNames.Count;
        return data;
    }

    [Fact]
    public void ExportNoteNamesTheRuleAndTheRemovedCountInInvariantForm()
    {
        var data = ManyCells(1500);
        var result = BackgroundRemovalService.Apply(data,
            BackgroundRemovalService.BuildPlan(data, Switched(BackgroundRemovalService.NewProjectSettings()), null, null));

        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
            string note = result.ShortNote();
            Assert.StartsWith("Negative controls: background removal on (", note);
            Assert.Contains("found in at least 50% of blanks and below 2x the max blank level", note);
            Assert.Contains("1,500 of 3,000 measurements removed", note);
            Assert.Contains("2 blank run(s), whole project", note);
            Assert.Contains("2 blank run(s) left out of the analyses", note);
            Assert.DoesNotContain("1.500", note);

            string header = result.HeaderTag();
            Assert.Equal("background removed (found in at least 50% of blanks and below 2x the max blank level): " +
                         "1,500 of 3,000 measurements, 2 blank run(s) left out", header);
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Fact]
    public void ExportNoteCountsEachRuleWhenEitherRemoves()
    {
        var data = TwoBlanksThreeCells();
        var settings = Switched(BackgroundRemovalService.NewProjectSettings());
        settings.RequireBothRules = false;
        var result = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, settings, null, null));

        // Either rule: every blank protein is frequent here, so frequency removes all five measurements first.
        string note = result.ShortNote();
        Assert.Contains("found in at least 50% of blanks or below 2x the max blank level", note);
        Assert.Contains("5 of 8 measurements removed (5 by frequency, 0 by intensity)", note);
    }

    [Fact]
    public void HeaderTagIsEmptyOrPlainWhenNothingIsRemoved()
    {
        var data = TwoBlanksThreeCells();

        // Blanks marked, removal off, blank runs kept: the data are as loaded.
        var keep = BackgroundRemovalService.NewProjectSettings();
        keep.Conditions.Add("Blank");
        keep.ExcludeBlankRunsFromAnalysis = false;
        var asLoaded = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, keep, null, null));
        Assert.Equal(string.Empty, asLoaded.HeaderTag());
        Assert.Equal(string.Empty, asLoaded.ShortNote());

        // Blanks marked and left out, removal off.
        var leaveOut = BackgroundRemovalService.NewProjectSettings();
        leaveOut.Conditions.Add("Blank");
        var leftOut = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, leaveOut, null, null));
        Assert.Equal("blank runs left out", leftOut.HeaderTag());
        Assert.Equal("Negative controls: 2 blank run(s) left out of the analyses", leftOut.ShortNote());
    }
}

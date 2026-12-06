using System.Globalization;
using System.Reflection;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Numbers a project keeps (the seeded settings, the GO parameters, the classification confidence threshold, the
/// Settings panel) are written and read the same way on every computer: a project written under en-US and opened under
/// pt-BR or de-DE, or written by an older version under pt-BR and opened under en-US, keeps its values ("0.05" never
/// reads back as 5). A prior weight the user types is read by the typed-number rule, never silently reinterpreted.
/// Several of these tests read or write the application's user settings, one object for the whole test process, so the
/// class runs alone.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class PersistedNumberCultureTests : IDisposable
{
    // The handlers some of these tests call can raise a message (a value out of range): it goes to the message service,
    // recorded and never shown, whatever ran before in the process.
    private readonly bool _unattendedBefore = AppMessageBox.Unattended;

    public PersistedNumberCultureTests() => AppMessageBox.Unattended = true;

    public void Dispose() => AppMessageBox.Unattended = _unattendedBefore;

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static TheoryData<string> Cultures => new() { "pt-BR", "de-DE" };

    /// <summary>The application's user settings (an internal class of the app), read and written by name.</summary>
    private static class AppSettings
    {
        private static readonly object Default = typeof(MainWindow).Assembly.GetType("SCPBrowser.Settings")!
            .GetProperty("Default", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;

        public static T Get<T>(string name) => (T)Default.GetType().GetProperty(name)!.GetValue(Default)!;

        public static void Set(string name, object value) => Default.GetType().GetProperty(name)!.SetValue(Default, value);

        public static void Save() => Default.GetType().GetMethod("Save")!.Invoke(Default, null);
    }

    private static async Task<string> NewProjectAsync()
    {
        string path = Path.Combine(TestData.NewScratchFolder("numbers"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        SqlitePools.Release(path);
        return path;
    }

    /// <summary>The text a project stores for <paramref name="key"/>, read straight from the settings table.</summary>
    private static async Task<string?> StoredTextAsync(string project, string key)
    {
        string? text = await new ProjectDatabaseService(project).GetSettingAsync(key);
        SqlitePools.Release(project);
        return text;
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task TheSettingsSeededIntoANewProjectAreStoredTheSameUnderEveryCulture(string culture)
    {
        string project = await NewProjectAsync();

        // The settings the seed writes, read in the same dispatcher call that seeds, right before it.
        var seeded = await Sta.RunAsync(async () =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var expected = (P: AppSettings.Get<double>("GOPValueCutoff"), C: AppSettings.Get<double>("ClassificationConfidenceThreshold"),
                            O: AppSettings.Get<int>("GOMinimumOverlap"));
            var window = new MainWindow();
            var seed = typeof(MainWindow).GetMethod("SeedProjectSettingsAsync", Private)
                ?? throw new InvalidOperationException("MainWindow.SeedProjectSettingsAsync not found.");
            await (Task)seed.Invoke(window, [new ProjectDatabaseService(project)])!;
            window.Close();
            return expected;
        });

        // Read as a computer in any other culture reads them: invariant.
        Assert.Equal(seeded.P,
            double.Parse((await StoredTextAsync(project, "GOPValueCutoff"))!, NumberStyles.Float, CultureInfo.InvariantCulture));
        Assert.Equal(seeded.C,
            double.Parse((await StoredTextAsync(project, "ClassificationConfidenceThreshold"))!, NumberStyles.Float, CultureInfo.InvariantCulture));
        Assert.Equal(seeded.O,
            int.Parse((await StoredTextAsync(project, "GOMinimumOverlap"))!, NumberStyles.Integer, CultureInfo.InvariantCulture));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task AConfidenceThresholdStoredByAnotherComputerIsReadAsStored(string culture)
    {
        string project = await NewProjectAsync();
        await new ProjectDatabaseService(project).SetSettingAsync("ClassificationConfidenceThreshold", "0.75");
        SqlitePools.Release(project);

        double shown = await Sta.RunAsync(async () =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var control = new PeptideTicControl();
            var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
            slider.Value = 0.3;
            control.SetDatabaseService(new ProjectDatabaseService(project));
            await ViewWait.UntilAsync(() => slider.Value != 0.3, "the stored threshold to reach the slider");
            return slider.Value;
        });

        Assert.Equal(0.75, shown, 6);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task AConfidenceThresholdIsStoredTheSameUnderEveryCulture(string culture)
    {
        string project = await NewProjectAsync();
        double savedSetting = AppSettings.Get<double>("ClassificationConfidenceThreshold");

        try
        {
            await Sta.RunAsync(async () =>
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                var control = new PeptideTicControl();
                control.SetDatabaseService(new ProjectDatabaseService(project));
                // The control reads the project's settings asynchronously; its last read (the k-means labels) fills this
                // field, so a commit made after it is not overwritten by the read.
                await ViewWait.UntilAsync(() => typeof(PeptideTicControl).GetField("_persistedClusterLabels", Private)!.GetValue(control) != null,
                    "the Explorer to read the project's settings");
                typeof(PeptideTicControl).GetField("_cellTypePredictions", Private)!.SetValue(control,
                    new Dictionary<string, CellTypePredictionResult> { ["run1"] = new() { TopCellType = "A" } });
                ((Slider)control.FindName("ConfidenceThresholdSlider")).Value = 0.75;
                typeof(PeptideTicControl).GetMethod("CommitConfidenceThreshold", Private)!.Invoke(control, null);
            });

            string? stored = null;
            await ViewWait.UntilAsync(async () => (stored = await StoredTextAsync(project, "ClassificationConfidenceThreshold")) != null,
                "the threshold to be stored");
            Assert.Equal(0.75, double.Parse(stored!, NumberStyles.Float, CultureInfo.InvariantCulture), 6);
        }
        finally
        {
            // The commit also saves the user setting; put it back.
            AppSettings.Set("ClassificationConfidenceThreshold", savedSetting);
            AppSettings.Save();
        }
    }

    [Theory]
    [InlineData("pt-BR", "1.5")]
    [InlineData("pt-BR", "1,5")]
    [InlineData("de-DE", "1.5")]
    [InlineData("de-DE", "1,5")]
    public void APriorWeightTypedWithEitherDecimalSeparatorIsReadAsTyped(string culture, string typed)
    {
        double weight = Sta.Run(() =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            try
            {
                var browser = new OmicBrowserControl();
                var box = new TextBox { Text = typed, Tag = "HeLa" };
                typeof(OmicBrowserControl).GetMethod("PriorWeight_LostFocus", Private)!
                    .Invoke(browser, [box, new System.Windows.RoutedEventArgs()]);
                return browser.GetPriorWeights().TryGetValue("HeLa", out double w) ? w : double.NaN;
            }
            finally { CultureInfo.CurrentCulture = saved; }
        });

        Assert.Equal(1.5, weight, 6);
    }

    [Theory]
    [InlineData("pt-BR", "0.05", "3")]
    [InlineData("de-DE", "0.05", "3")]
    [InlineData("en-US", "0,05", "3")]
    public async Task TheGoAnalysisRunsWithTheStoredParameters(string culture, string storedPValue, string storedOverlap)
    {
        string project = await NewProjectAsync();
        var db = new ProjectDatabaseService(project);
        await db.SetSettingAsync("GOPValueCutoff", storedPValue);
        await db.SetSettingAsync("GOMinimumOverlap", storedOverlap);
        SqlitePools.Release(project);

        // The parameters LoadGoEnrichmentAsync hands to the enrichment (a GO database is needed past this point).
        var (pValue, overlap) = await Sta.RunAsync(async () =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            return await MainControl.ReadGoParametersAsync(new ProjectDatabaseService(project));
        });

        Assert.Equal(0.05, pValue, 12);
        Assert.Equal(3, overlap);
    }

    [Theory]
    [InlineData("en-US", "0,02", "0,75")]
    [InlineData("pt-BR", "0.02", "0.75")]
    public async Task TheSettingsPanelShowsTheStoredValuesAndKeepsThemOnAnUnrelatedSave(string culture, string pValue, string threshold)
    {
        string project = await NewProjectAsync();
        var db = new ProjectDatabaseService(project);
        await db.SetSettingAsync("GOPValueCutoff", pValue);
        await db.SetSettingAsync("ClassificationConfidenceThreshold", threshold);
        SqlitePools.Release(project);
        var saved = (P: AppSettings.Get<double>("GOPValueCutoff"), O: AppSettings.Get<int>("GOMinimumOverlap"),
                     C: AppSettings.Get<double>("ClassificationConfidenceThreshold"));

        try
        {
            var shown = await Sta.RunAsync(async () =>
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                var panel = new SettingsControl();
                panel.SetDatabaseService(new ProjectDatabaseService(project));
                await (Task)typeof(SettingsControl).GetMethod("LoadSettingsAsync", Private)!.Invoke(panel, null)!;
                var p = ((Xceed.Wpf.Toolkit.DoubleUpDown)panel.FindName("PValueUpDown")).Value;
                var c = ((Xceed.Wpf.Toolkit.DoubleUpDown)panel.FindName("ConfidenceThresholdUpDown")).Value;

                // An unrelated edit, then Save.
                var overlap = (Xceed.Wpf.Toolkit.IntegerUpDown)panel.FindName("MinOverlapUpDown");
                overlap.Value = (overlap.Value ?? 3) + 1;
                typeof(SettingsControl).GetMethod("SaveSettings_Click", Private)!.Invoke(panel, [panel, new System.Windows.RoutedEventArgs()]);
                return (p, c, Overlap: overlap.Value!.Value);
            });

            // The save writes the p-value, the edited overlap, then the threshold: it has run once the overlap is the
            // edited one and both numbers read back as stored the same everywhere.
            string? storedP = null, storedC = null;
            string newOverlap = shown.Overlap.ToString(CultureInfo.InvariantCulture);
            static bool Reads(string? text, double expected) =>
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value == expected;
            await ViewWait.UntilAsync(async () =>
            {
                string? storedO = await StoredTextAsync(project, "GOMinimumOverlap");
                storedP = await StoredTextAsync(project, "GOPValueCutoff");
                storedC = await StoredTextAsync(project, "ClassificationConfidenceThreshold");
                return storedO == newOverlap && Reads(storedP, 0.02) && Reads(storedC, 0.75);
            }, "the settings to be saved");

            Assert.Equal(0.02, shown.p);
            Assert.Equal(0.75, shown.c);
            Assert.Equal(0.02, double.Parse(storedP!, NumberStyles.Float, CultureInfo.InvariantCulture));
            Assert.Equal(0.75, double.Parse(storedC!, NumberStyles.Float, CultureInfo.InvariantCulture));
        }
        finally
        {
            // Save also writes the user settings; put them back.
            AppSettings.Set("GOPValueCutoff", saved.P);
            AppSettings.Set("GOMinimumOverlap", saved.O);
            AppSettings.Set("ClassificationConfidenceThreshold", saved.C);
            AppSettings.Save();
        }
    }

    [Theory]
    [InlineData("en-US", "0,5", 0.5)]
    [InlineData("en-US", "0.5", 0.5)]
    [InlineData("pt-BR", "0,5", 0.5)]
    [InlineData("pt-BR", "0.5", 0.5)]
    [InlineData("de-DE", "0,5", 0.5)]
    [InlineData("de-DE", "0.5", 0.5)]
    [InlineData("en-US", "1,000.5", 1000.5)]
    [InlineData("pt-BR", "1.000,5", 1000.5)]
    [InlineData("en-US", "1000", 1000.0)]
    public void ATypedPriorWeightIsReadByTheTypedNumberRule(string culture, string typed, double expected)
    {
        var (weight, problem) = TypePriorWeight(culture, typed);
        Assert.Null(problem);
        Assert.Equal(expected, weight, 9);
    }

    [Theory]
    [InlineData("en-US", "1,000")]
    [InlineData("en-US", "1.000")]
    [InlineData("pt-BR", "1,000")]
    [InlineData("pt-BR", "1.000")]
    [InlineData("de-DE", "1,000")]
    [InlineData("de-DE", "1.000")]
    public void ATypedPriorWeightThatCouldBeAThousandOrOneIsNotApplied(string culture, string typed)
    {
        var (weight, problem) = TypePriorWeight(culture, typed);
        Assert.True(double.IsNaN(weight), $"applied {weight}");
        Assert.Equal($"\"{typed}\" could be read as 1000 or as 1. Type it without a thousands separator: 1000 or 1.", problem);
    }

    [Theory]
    [InlineData("pt-BR", "1,000.5")]
    [InlineData("en-US", "1.000,5")]
    public void ATypedPriorWeightInTheOtherConventionIsNotApplied(string culture, string typed)
    {
        var (weight, problem) = TypePriorWeight(culture, typed);
        Assert.True(double.IsNaN(weight), $"applied {weight}");
        Assert.StartsWith($"\"{typed}\" is not a number written as {culture} writes them", problem);
    }

    /// <summary>
    /// Types <paramref name="typed"/> into a prior weight box under <paramref name="culture"/> and leaves the box.
    /// Returns the weight applied (NaN when none) and the message the box shows (null when none).
    /// </summary>
    private static (double Weight, string? Problem) TypePriorWeight(string culture, string typed) => Sta.Run(() =>
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            var browser = new OmicBrowserControl();
            var box = new TextBox { Text = typed, Tag = "HeLa", ToolTip = "Prior weight for this cell type (auto-normalized when reclassifying)" };
            typeof(OmicBrowserControl).GetMethod("PriorWeight_LostFocus", Private)!
                .Invoke(browser, [box, new System.Windows.RoutedEventArgs()]);
            double weight = browser.GetPriorWeights().TryGetValue("HeLa", out double w) ? w : double.NaN;
            string? problem = box.ToolTip as string;
            return (weight, problem == "Prior weight for this cell type (auto-normalized when reclassifying)" ? null : problem);
        }
        finally { CultureInfo.CurrentCulture = saved; }
    });
}

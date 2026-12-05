using System.Globalization;
using System.Reflection;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Numbers a project keeps (the seeded settings, the classification confidence threshold) and the prior weight a user
/// types are written and read the same way on every computer. A project written under en-US and opened under pt-BR or
/// de-DE (or the other way round) keeps its values: "0.05" never reads back as 5.
/// </summary>
public class PersistedNumberCultureTests
{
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
        SqliteConnection.ClearAllPools();
        return path;
    }

    /// <summary>The text a project stores for <paramref name="key"/>, read straight from the settings table.</summary>
    private static async Task<string?> StoredTextAsync(string project, string key)
    {
        string? text = await new ProjectDatabaseService(project).GetSettingAsync(key);
        SqliteConnection.ClearAllPools();
        return text;
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task TheSettingsSeededIntoANewProjectAreStoredTheSameUnderEveryCulture(string culture)
    {
        string project = await NewProjectAsync();

        await Sta.RunAsync(async () =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var window = new MainWindow();
            var seed = typeof(MainWindow).GetMethod("SeedProjectSettingsAsync", Private)
                ?? throw new InvalidOperationException("MainWindow.SeedProjectSettingsAsync not found.");
            await (Task)seed.Invoke(window, [new ProjectDatabaseService(project)])!;
            window.Close();
        });

        // Read as a computer in any other culture reads them: invariant.
        Assert.Equal(AppSettings.Get<double>("GOPValueCutoff"),
            double.Parse((await StoredTextAsync(project, "GOPValueCutoff"))!, NumberStyles.Float, CultureInfo.InvariantCulture));
        Assert.Equal(AppSettings.Get<double>("ClassificationConfidenceThreshold"),
            double.Parse((await StoredTextAsync(project, "ClassificationConfidenceThreshold"))!, NumberStyles.Float, CultureInfo.InvariantCulture));
        Assert.Equal(AppSettings.Get<int>("GOMinimumOverlap"),
            int.Parse((await StoredTextAsync(project, "GOMinimumOverlap"))!, NumberStyles.Integer, CultureInfo.InvariantCulture));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task AConfidenceThresholdStoredByAnotherComputerIsReadAsStored(string culture)
    {
        string project = await NewProjectAsync();
        await new ProjectDatabaseService(project).SetSettingAsync("ClassificationConfidenceThreshold", "0.75");
        SqliteConnection.ClearAllPools();

        double shown = await Sta.RunAsync(async () =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var control = new PeptideTicControl();
            var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
            slider.Value = 0.3;
            control.SetDatabaseService(new ProjectDatabaseService(project));
            for (int i = 0; i < 200 && slider.Value == 0.3; i++)
                await Task.Delay(10);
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
                await Task.Delay(50);
                typeof(PeptideTicControl).GetField("_cellTypePredictions", Private)!.SetValue(control,
                    new Dictionary<string, CellTypePredictionResult> { ["run1"] = new() { TopCellType = "A" } });
                ((Slider)control.FindName("ConfidenceThresholdSlider")).Value = 0.75;
                typeof(PeptideTicControl).GetMethod("CommitConfidenceThreshold", Private)!.Invoke(control, null);
            });

            string? stored = null;
            for (int i = 0; i < 200 && stored == null; i++)
            {
                stored = await StoredTextAsync(project, "ClassificationConfidenceThreshold");
                if (stored == null) await Task.Delay(10);
            }
            Assert.NotNull(stored);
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
}

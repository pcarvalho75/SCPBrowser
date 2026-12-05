using System.Configuration;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Controls;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// A test process keeps the application's user settings to itself. The default store is one user.config file whose
/// path depends only on the test host executable, so every test process on the machine would read and write the same
/// file: a run holding it made another run's first settings read throw, and a value saved by one run was read by the
/// next.
/// </summary>
public class SettingsStoreTests
{
    private const string Threshold = "ClassificationConfidenceThreshold";

    private static ApplicationSettingsBase AppSettings() =>
        (ApplicationSettingsBase)typeof(App).Assembly.GetType("SCPBrowser.Settings", throwOnError: true)!
            .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>What the store behind a setting holds now, read afresh from the store rather than from the cache.</summary>
    private static object StoredValue(ApplicationSettingsBase settings, string name)
    {
        var property = settings.Properties[name]!;
        var one = new SettingsPropertyCollection { property };
        return property.Provider.GetPropertyValues(settings.Context, one)[name]!.PropertyValue;
    }

    [Fact]
    public void NoSettingIsKeptInTheSharedUserFile()
    {
        var settings = AppSettings();

        Assert.All(settings.Properties.Cast<SettingsProperty>(), p => Assert.IsNotType<LocalFileSettingsProvider>(p.Provider));
        Assert.DoesNotContain(settings.Providers.Cast<SettingsProvider>(), p => p is LocalFileSettingsProvider);
    }

    [Fact]
    public void TheExplorerSavesItsThresholdIntoThisProcessOnly()
    {
        var settings = AppSettings();
        // Until this process saves the threshold, the store holds the declared default, whatever another process saved.
        var store = Assert.IsType<InMemorySettingsProvider>(settings.Properties[Threshold]!.Provider);
        if (!store.HasSaved(Threshold))
            Assert.Equal(double.Parse((string)settings.Properties[Threshold]!.DefaultValue, System.Globalization.CultureInfo.InvariantCulture),
                         (double)StoredValue(settings, Threshold), 9);

        // A value of this process's own, so that two test processes running at once save different values.
        double mine = 0.05 * (1 + Environment.ProcessId % 19);
        if (Math.Abs((double)settings[Threshold] - mine) < 1e-9) mine = mine >= 0.5 ? mine - 0.05 : mine + 0.05;

        Sta.Run(() =>
        {
            var control = new PeptideTicControl();
            control.SetCellTypePredictions(TwoPredictions(), new Dictionary<string, Color> { ["TypeA"] = Colors.SteelBlue, ["TypeB"] = Colors.IndianRed });
            ((Slider)control.FindName("ConfidenceThresholdSlider")).Value = mine;
        });
        // The slider saves once it has been quiet for 250 ms.
        Thread.Sleep(450);
        Sta.WaitForIdle();

        Assert.Equal(mine, (double)settings[Threshold], 9);
        Assert.Equal(mine, (double)StoredValue(settings, Threshold), 9);
    }

    private static Dictionary<string, CellTypePredictionResult> TwoPredictions()
    {
        CellTypePredictionResult Make(string top, string other, double confidence) => new()
        {
            TopCellType = top,
            Confidence = confidence,
            Scores = new Dictionary<string, CellTypeScore> { [top] = new CellTypeScore(), [other] = new CellTypeScore() },
        };
        return new Dictionary<string, CellTypePredictionResult>
        {
            ["run_A"] = Make("TypeA", "TypeB", 0.9),
            ["run_B"] = Make("TypeB", "TypeA", 0.4),
        };
    }
}

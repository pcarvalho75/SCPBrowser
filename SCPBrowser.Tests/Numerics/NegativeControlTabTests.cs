using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The Negative Controls tab says what is true of its numbers: a box with a valid number is never marked wrong nor does it
/// hold Apply back, the outliers left out and the blanks kept are described by their own counts, and a weak blank signal
/// is a small share, not zero.
/// </summary>
public class NegativeControlTabTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>The tab on blanks with these protein counts and four cells, the blanks marked as negative controls. Blanks carry 3% of a cell's signal.</summary>
    private static ConditionsBrowserControl Tab(int[] blanks, params string[] excluded)
    {
        var data = new ProteomicsData();
        void Add(string run, string condition, int proteins, double signal)
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = condition;
            data.ProteinCountPerFile[run] = proteins;
            data.TotalIonCurrentPerFile[run] = signal;
            data.ProteinsPerFile[run] = condition == "Blank" ? ["P1"] : ["P1", "P2"];
            data.PeptidesPerFile[run] = [];
        }
        for (int i = 0; i < blanks.Length; i++) Add($"blank{i + 1}", "Blank", blanks[i], 3);
        for (int i = 0; i < 4; i++) Add($"cell{i + 1}", "Cell", 2000, 100);
        data.ProteinQuantMatrix["P1"] = data.RawFileNames.ToDictionary(run => run, run => run.StartsWith("blank", StringComparison.Ordinal) ? 3.0 : 60.0);

        var tab = new ConditionsBrowserControl { LoadedDataSource = () => data };
        typeof(ConditionsBrowserControl).GetField("_allRawFiles", Private)!.SetValue(tab,
            data.RawFileNames.Select(run => new RawFileInfo { RawFileName = run, BiologicalCondition = data.BiologicalConditionPerFile[run] }).ToList());
        typeof(ConditionsBrowserControl).GetField("_excludedRuns", Private)!.SetValue(tab, new HashSet<string>(excluded));
        ((NegativeControlSettings)typeof(ConditionsBrowserControl).GetField("_draft", Private)!.GetValue(tab)!).Conditions.Add("Blank");
        Refresh(tab);
        return tab;
    }

    private static void Refresh(ConditionsBrowserControl tab) =>
        typeof(ConditionsBrowserControl).GetMethod("RefreshNegativeControls", Private)!.Invoke(tab, [false]);

    private static T Named<T>(ConditionsBrowserControl tab, string name) where T : class => (T)tab.FindName(name);

    private static bool MarkedWrong(TextBox box) => box.BorderBrush is SolidColorBrush { Color: { R: 0xdc, G: 0x26, B: 0x26 } };

    [Fact]
    public void ANumberPutBackByTheTabIsValidAndFreesApply()
    {
        var (cleared, ticked, discarded) = Sta.Run(() =>
        {
            var tab = Tab([100, 110, 400]);
            var box = Named<TextBox>(tab, "MinFractionBox");
            (string, bool, bool) State() => (box.Text, MarkedWrong(box), Named<Button>(tab, "ApplyNegativeControlsButton").IsEnabled);

            box.Text = "";                                                        // cleared to type another number
            var whileEmpty = State();
            Named<CheckBox>(tab, "RemovalEnabledCheckBox").IsChecked = true;      // another option is ticked first
            var after = State();
            box.Text = "abc";
            tab.DiscardNegativeControlChanges();
            Named<CheckBox>(tab, "IntensityCheckBox").IsChecked = true;
            return (whileEmpty, after, (box.Text, MarkedWrong(box)));
        });

        Assert.Equal(("", true, false), cleared);
        Assert.Equal(("50", false, true), ticked);
        Assert.Equal(("50", false), discarded);
    }

    [Fact]
    public async Task ApplyWithAWrongNumberSaysWhyNothingHappens()
    {
        string project = Path.Combine(TestData.NewScratchFolder("ncapply"), "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
        var (applied, messages) = await Sta.RunAsync(async () =>
        {
            var tab = Tab([100, 110, 400]);
            typeof(ConditionsBrowserControl).GetField("_databasePath", Private)!.SetValue(tab, project);
            Named<TextBox>(tab, "IntensityFactorBox").Text = "-1";
            using var said = TestMessages.Start();
            return (await tab.ApplyNegativeControlsAsync(), said.Select(m => m.Text).ToList());
        });
        SqlitePools.Release(project);

        Assert.False(applied);
        Assert.Contains("red border", Assert.Single(messages));
    }

    [Theory]
    [InlineData(new[] { 100, 110, 400 }, "Left out 1 blank with 400 protein groups (the 2 used have a median of 105). Check it in the plot before applying.")]
    [InlineData(new[] { 100, 101, 110, 120, 400, 500 }, "Left out 2 blanks with 400 to 500 protein groups (the 4 used have a median of 105.5). Check them in the plot before applying.")]
    public void TheOutliersAndTheBlanksUsedAreDescribedByTheirOwnCounts(int[] blanks, string expected)
    {
        string text = Sta.Run(() =>
        {
            var tab = Tab(blanks);
            typeof(ConditionsBrowserControl).GetMethod("SuggestOutliersButton_Click", Private)!.Invoke(tab, [tab, new System.Windows.RoutedEventArgs()]);
            return Named<TextBlock>(tab, "NcSuggestText").Text;
        });

        Assert.Equal(expected, text);
    }

    [Fact]
    public void ABlankExcludedInTheExplorerIsNoMeasureOfTheOthers()
    {
        // Without the two excluded blanks the third of the rest is no outlier: 300 is under 1.5 times their median, 260.
        var (text, leftOut) = Sta.Run(() =>
        {
            var tab = Tab([250, 260, 300, 90, 95], "blank4", "blank5");
            typeof(ConditionsBrowserControl).GetMethod("SuggestOutliersButton_Click", Private)!.Invoke(tab, [tab, new System.Windows.RoutedEventArgs()]);
            var draft = (NegativeControlSettings)typeof(ConditionsBrowserControl).GetField("_draft", Private)!.GetValue(tab)!;
            return (Named<TextBlock>(tab, "NcSuggestText").Text, draft.LeftOutRuns.Count);
        });

        Assert.StartsWith("No outlier", text);
        Assert.Contains("(median 260)", text);
        Assert.Equal(0, leftOut);
    }

    [Fact]
    public void AWeakBlankSignalIsASmallShareNotZero()
    {
        string preview = Sta.Run(() => string.Join("\n", Named<StackPanel>(Tab([100, 110, 400]), "PreviewPanel").Children.OfType<TextBlock>().Select(t => t.Text)));

        Assert.Contains("blank signal 3% of the cells'", preview);
        Assert.DoesNotContain("0x", preview);
    }

    [Theory]
    [InlineData(0.456, "46%")]
    [InlineData(0.032, "3.2%")]
    [InlineData(0.0024, "0.24%")]
    [InlineData(0.00001, "less than 0.01%")]
    [InlineData(0.0, "0%")]
    public void AShareIsWrittenWithTheDigitsItNeeds(double share, string expected) =>
        Assert.Equal(expected, typeof(ConditionsBrowserControl).GetMethod("ShareText", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [share]));
}

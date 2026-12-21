using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SCPBrowser.Services;
using SCPBrowser.Tests.Filters;
using SCPBrowser.Tests.Infrastructure;
using TransmutationLearning;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>
/// Labels, markers and reports belong to the cells they were made from: when the cells or the labels change they are
/// cleared, and an exported panel is described by its own data, never by what the window shows later.
/// </summary>
public class ResultOwnershipTests
{
    private static T Named<T>(TransmutationControl window, string name) where T : class => (T)window.FindName(name);
    private static void Press(TransmutationControl window, string button) =>
        Named<Button>(window, button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static TransmutationControl Window(TransmutationDataset dataset)
    {
        var window = new TransmutationControl();
        window.ShowDataset(dataset);
        return window;
    }

    private static async Task SelectMarkersAsync(TransmutationControl window)
    {
        await window.RunFeatureSelectionAsync();
        var all = (Button)LogicalTree(window).OfType<Button>().Single(b => Equals(b.Content, "Select All Passing"));
        all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(Named<Button>(window, "ExportPrefButton").IsEnabled, "no marker was selected");
    }

    private static IEnumerable<object> LogicalTree(object node)
    {
        yield return node;
        if (node is DependencyObject parent)
            foreach (object child in LogicalTreeHelper.GetChildren(parent))
                foreach (object nested in LogicalTree(child))
                    yield return nested;
    }

    private static void AssertNoMarkers(TransmutationControl window)
    {
        Assert.False(Named<Button>(window, "ExportPrefButton").IsEnabled, "Export .pref is still on");
        Assert.False(Named<Button>(window, "ViewPanelReportButton").IsEnabled, "View Panel Report is still on");
        Assert.Null(Named<DataGrid>(window, "ProteinStatsGrid").ItemsSource);
        Assert.Equal("0", Named<TextBlock>(window, "SelectedMarkersCountText").Text);
        Assert.Equal("-", Named<TextBlock>(window, "PanelTotalMarkersText").Text);
    }

    [Fact]
    public Task ExportIsOffAfterAnotherFileIsLoadedUntilMarkersAreChosenAgain() => Sta.RunAsync(async () =>
    {
        var window = Window(PlantedCells.TwoTypes("a", "A.parquet"));
        await SelectMarkersAsync(window);

        window.ShowDataset(PlantedCells.TwoTypes("b", "B.parquet"));
        AssertNoMarkers(window);

        await SelectMarkersAsync(window);
    });

    [Fact]
    public Task AnotherThresholdOrAnotherSetOfTypesClearsTheMarkersWhenTheUserAgrees() => Sta.RunAsync(async () =>
    {
        var window = Window(PlantedCells.TwoTypes());
        var slider = Named<Slider>(window, "ThresholdSlider");
        await SelectMarkersAsync(window);
        double before = window.FilteredData.DeltaThreshold;

        // The question is answered with its default button, No: everything stays.
        using (var messages = TestMessages.Start())
        {
            slider.Value = 0.0;
            var asked = Assert.Single(messages);
            Assert.Contains("selected markers", asked.Text);
            Assert.Equal(MessageBoxResult.No, asked.Answer);
        }
        Assert.Equal(before, window.FilteredData.DeltaThreshold);
        Assert.Equal(before, slider.Value);
        Assert.Equal(before.ToString("F4"), Named<TextBlock>(window, "ThresholdValueText").Text);
        Assert.True(Named<Button>(window, "ExportPrefButton").IsEnabled);

        var type = Named<StackPanel>(window, "ValidCellTypesPanel").Children.OfType<CheckBox>().First();
        type.IsChecked = false;
        Assert.True(type.IsChecked);
        Assert.Equal(2, window.FilteredData.ValidLabelSet.Count);
    });

    [Fact]
    public Task WithNothingToLoseTheThresholdActsAtOnceAndNobodyIsAsked() => Sta.RunAsync(async () =>
    {
        var window = Window(PlantedCells.TwoTypes());
        using var messages = TestMessages.Start();

        Named<Slider>(window, "ThresholdSlider").Value = 0.0;

        Assert.Empty(messages);
        Assert.Equal(0.0, window.FilteredData.DeltaThreshold);
        Assert.Equal(20, window.FilteredData.TotalRetained);
        await Task.CompletedTask;
    });

    [Fact]
    public void DraggingTheThresholdChangesTheCellsOnceOnRelease() => Sta.Run(() =>
    {
        var window = Window(PlantedCells.TwoTypes());
        var slider = Named<Slider>(window, "ThresholdSlider");
        var before = window.FilteredData;

        slider.RaiseEvent(new DragStartedEventArgs(0, 0));
        foreach (double value in new[] { 0.0, 0.1, 0.203 })
        {
            slider.Value = value;
            Assert.Same(before, window.FilteredData);
            Assert.Equal(value.ToString("F4"), Named<TextBlock>(window, "ThresholdValueText").Text);
        }
        slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false));

        Assert.Equal(0.203, window.FilteredData.DeltaThreshold);
        Assert.Equal(14, window.FilteredData.TotalRetained);
    });

    [Fact]
    public void TheSavedOrderIsReadOncePerFileAndAFileThatCannotBeReadIsReported() => Sta.Run(() =>
    {
        string parquet = Path.Combine(TestData.NewScratchFolder("order"), "report.parquet");
        string order = parquet + ".distillorder.json";
        File.WriteAllText(order, "[\"T1\",\"T0\"]");
        File.WriteAllText(parquet + ".distillweights.json", "not json");
        var window = new TransmutationControl();

        window.ShowDataset(PlantedCells.TwoTypes(), parquet);
        Assert.Contains("report.parquet.distillweights.json could not be read", Named<TextBlock>(window, "StatusText").Text);

        // With the file gone the order still holds: moving the threshold does not go back to the disk.
        File.Delete(order);
        Named<Slider>(window, "ThresholdSlider").Value = 0.0;
        Assert.Equal(new[] { "T1", "T0" }, Named<ListBox>(window, "ExpectedDistributionListBox").Items
            .Cast<object>().Select(item => (string)item.GetType().GetProperty("CellType")!.GetValue(item)!));
    });

    [Fact]
    public void OtsusThresholdIsTheOneShownAlsoAboveOneHalf() => Sta.Run(() =>
    {
        var dataset = PlantedCells.TwoTypes();
        for (int i = 0; i < dataset.Classifications.Count; i++)
            dataset.Classifications[i].DeltaNext = i < 10 ? 0.1 : 0.9;
        var window = Window(dataset);
        double otsu = window.FilteredData.DeltaThreshold;
        Named<Slider>(window, "ThresholdSlider").Value = 0.0;

        Press(window, "OtsuButton");

        Assert.Equal(otsu, window.FilteredData.DeltaThreshold);
        Assert.Equal(otsu, Named<Slider>(window, "ThresholdSlider").Value);
        Assert.Equal(otsu.ToString("F4"), Named<TextBlock>(window, "ThresholdValueText").Text);
        Assert.Equal(10, window.FilteredData.TotalRetained);
    });

    [Fact]
    public Task AnExportNamesTheDataItsMarkersCameFrom() => Sta.RunAsync(async () =>
    {
        var window = Window(PlantedCells.TwoTypes("a", "A.parquet"));
        await SelectMarkersAsync(window);
        string path = Path.Combine(TestData.NewScratchFolder("pref"), "panel.pref");

        using (FilePicker.AnswerWith(_ => path))
            Press(window, "ExportPrefButton");

        var lines = File.ReadAllLines(path);
        Assert.Contains("##SourceDataset:A.parquet", lines);
        Assert.Contains("##ClassificationSource:singler.tsv", lines);
        Assert.Contains($"##TotalCellsRetained:{window.FilteredData.TotalRetained}", lines);
        Assert.Contains(FormattableString.Invariant($"##DeltaThreshold:{window.FilteredData.DeltaThreshold:F4}"), lines);
    });

    [Fact]
    public void ThePrefFileIsTheSameOnABrazilianWindows()
    {
        var dataset = PlantedCells.TwoTypes();
        var service = new FeatureSelectionService();
        var result = service.ComputeProteinStatistics(dataset.Filter(0.0512, dataset.CellTypes), dataset, new FeatureSelectionCriteria());
        service.SelectAllPassing(result);
        var reference = new ProteomicsReferenceExporter().BuildReference(result);
        reference.Metadata.DistillationApplied = true;
        reference.Metadata.DistillationSensitivity = 0.35;

        var files = new[] { "en-US", "pt-BR", "fi-FI" }.Select(culture =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            try { return ProteomicsReferenceExporter.Format(reference); }
            finally { CultureInfo.CurrentCulture = saved; }
        }).ToList();

        Assert.Contains("##DeltaThreshold:0.0512", files[0]);
        Assert.Contains("##DistillationSensitivity:0.35", files[0]);
        Assert.Contains("det>=30%;delta>=0.50", files[0]);
        Assert.All(files, file => Assert.Equal(files[0], file));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("pt-BR")]
    public void TheCriteriaOnScreenAreReadAsTheNumbersTheyShow(string culture) => Sta.Run(() =>
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            var window = new TransmutationControl();
            foreach (string combo in new[] { "MaxPValueCombo", "MinDetectionCombo", "MinSpecificityCombo", "MinCellFractionCombo", "KNeighborsCombo", "MinConfidenceCombo" })
                foreach (var item in Named<ComboBox>(window, combo).Items.Cast<ComboBoxItem>())
                {
                    string shown = (string)item.Content;
                    double expected = double.Parse(shown.TrimEnd('%'), CultureInfo.InvariantCulture) / (shown.EndsWith('%') ? 100 : 1);
                    Assert.Equal(expected, double.Parse((string)item.Tag, CultureInfo.InvariantCulture), 12);
                }

            var criteria = window.ReadCriteria();
            Assert.Equal((0.10, 0.30, 0.50, 0.30), (criteria.MaxPValue, criteria.MinDetectionRate, criteria.MinSpecificityDelta, criteria.MinCellFraction));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    });

    [Fact]
    public Task TwoFilesAreLoadedFromDiskAndAFailedLoadLeavesTheDataAndTheirNames() => Sta.RunAsync(async () =>
    {
        string folder = TestData.NewScratchFolder("transmutation");
        string parquet = Path.Combine(folder, "report.parquet"), singler = Path.Combine(folder, "singler.tsv"), broken = Path.Combine(folder, "broken.tsv");
        await FilterReport.WriteAsync(parquet, Enumerable.Range(0, 24)
            .Select(i => new FilterRow($"run{i % 4}", $"Q{i / 4}", $"PEP{i}", 1000 + i, 0.001f)).ToList());
        File.WriteAllText(singler, "Run\tlabels\tdelta.next\n" + string.Concat(Enumerable.Range(0, 4).Select(i => $"run{i}\tT{i % 2}\t0.{i + 1}\n")) + "run9\n");
        File.WriteAllText(broken, "Run\tlabels\tdelta.next\nrun0\tT0\t0,1\n");
        var window = new TransmutationControl();

        await window.LoadDataAsync(parquet, singler);

        Assert.Equal(("report.parquet", "singler.tsv", 4, 6), (window.Dataset.DataFile, window.Dataset.ClassificationFile, window.Dataset.TotalMatchedRuns, window.Dataset.TotalProteins));
        Assert.Contains("1 row of the classification file had too few columns", Named<TextBlock>(window, "StatusText").Text);

        var loaded = window.Dataset;
        Named<TextBox>(window, "MetadataPathTextBox").Text = broken;
        using var messages = TestMessages.Start();
        await window.LoadDataAsync(parquet, broken);

        Assert.Contains("\"0,1\"", Assert.Single(messages).Text);
        Assert.Same(loaded, window.Dataset);
        Assert.Equal(singler, Named<TextBox>(window, "MetadataPathTextBox").Text);
        Assert.Equal(Visibility.Collapsed, Named<Border>(window, "LoadingOverlay").Visibility);
    });
}

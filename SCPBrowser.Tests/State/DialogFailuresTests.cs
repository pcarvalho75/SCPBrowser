using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// What a dialog and the program's start do when something fails: an earlier lookup or file leaves nothing behind, one
/// error is shown at a time, and a script's dump holds the warning of its start. Never shown.
/// </summary>
public sealed class DialogFailuresTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("dialogfailures");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static T Named<T>(FrameworkElement owner, string name) where T : class => (T)owner.FindName(name);

    private static object? Call(object owner, string method, params object?[] arguments) =>
        owner.GetType().GetMethod(method, Private)!.Invoke(owner, arguments);

    [Fact]
    public void ALoadingOfZeroAmongZerosHasABarOfTheSmallestWidth()
    {
        double width = Sta.Run(() => new LoadingDisplayItem("P1", 0, 0, new Dictionary<string, UniProtEntry>()).BarWidth);
        Assert.Equal(2, width);
    }

    /// <summary>UniProt without any of the proteins; the first request waits until <see cref="Release"/>.</summary>
    private sealed class SlowUniProt : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requests) == 1)
                await Release.Task.WaitAsync(cancellationToken);
            return request.RequestUri!.AbsolutePath.EndsWith("/search")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"results":[]}""", Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task AnotherNumberOfLoadingsEndsTheEarlierLookupAndAProteinUniProtLacksOffersNoPage()
    {
        var (second, afterFirst, tooltip) = await Sta.RunAsync(async () =>
        {
            var names = Enumerable.Range(0, 30).Select(i => $"P{10000 + i}").ToList();
            var loadings = new double[30, 1];
            for (int i = 0; i < 30; i++)
                loadings[i, 0] = 1 - i / 100.0;
            var network = new SlowUniProt();
            var dialog = new PcaLoadingsDialog(names, loadings, [0.6], new UniProtService(network));
            Task first = dialog.Fetching;
            Named<ComboBox>(dialog, "TopNComboBox").SelectedIndex = 2;   // twenty instead of ten
            await dialog.Fetching;
            var status = Named<TextBlock>(dialog, "FetchStatusText");
            string shown = status.Text;
            network.Release.SetResult();
            await Task.WhenAny(first);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);
            string after = status.Text;
            string tip = ((IEnumerable<LoadingDisplayItem>)Named<ItemsControl>(dialog, "Pc1LoadingsList").ItemsSource).First().Tooltip;
            dialog.Close();
            return (shown, after, tip);
        });

        Assert.Contains("20 not in UniProt", second);
        Assert.Equal(second, afterFirst);
        Assert.DoesNotContain("Click to open", tooltip);
    }

    [Fact]
    public void CopiedLoadingsHaveADecimalPointOnABrazilianWindows()
    {
        var before = CultureInfo.CurrentCulture;
        string text;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
            text = PcaLoadingsDialog.CopyText(["P1", "P2"], new[,] { { 0.1234, 0.5 }, { -0.8, 0.25 } }, [0.612, 0.3], 10,
                new Dictionary<string, UniProtEntry>());
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        Assert.Contains("P1\t\t0.1234\t", text);
        Assert.Contains("P2\t\t-0.8000\t", text);
        Assert.DoesNotContain(",1234", text);
        Assert.Contains("61.2", text);
        Assert.Contains("PC2 Loadings:", text);
    }

    [Fact]
    public void AFileThatCannotBeReadLeavesNothingOfTheOneBefore()
    {
        string good = System.IO.Path.Combine(_folder, "good.xlsx"), bad = System.IO.Path.Combine(_folder, "bad.xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(good, [["Genes", @"C:\d\A\r1.raw", @"C:\d\B\r2.raw"], ["G1", 10.0, 20.0], ["G2", 5.0, 7.0]]);
        File.WriteAllText(bad, "not a workbook");
        string project = System.IO.Path.Combine(_folder, "project.db");

        var (rowsBefore, rows, path, summary, canImport) = Sta.Run(() =>
        {
            string pick = good;
            using var answer = FilePicker.AnswerWith(_ => pick);
            var dialog = new ImportGeneMatrixDialog(new ParquetDataService(project), new PlateService(project), _folder);
            Call(dialog, "BrowseFile_Click", dialog, new RoutedEventArgs());
            var grid = Named<DataGrid>(dialog, "RawFilesDataGrid");
            int before = grid.Items.Count;
            pick = bad;
            Call(dialog, "BrowseFile_Click", dialog, new RoutedEventArgs());
            var result = (before, grid.Items.Count, Named<TextBlock>(dialog, "FilePathTextBox").Text,
                Named<TextBlock>(dialog, "SummaryText").Text, Named<Button>(dialog, "ImportButton").IsEnabled);
            dialog.Close();
            return result;
        });

        Assert.Equal(2, rowsBefore);
        Assert.Equal(0, rows);
        Assert.Equal("", path);
        Assert.Equal("", summary);
        Assert.False(canImport);
    }

    [Fact]
    public void AnErrorThatComesBackWhileOneIsShownOpensNoSecondBox()
    {
        var show = typeof(App).GetMethod("ShowErrorOnce", BindingFlags.Static | BindingFlags.NonPublic)!;
        var (shown, nested, again) = Sta.Run(() =>
        {
            int boxes = 0;
            bool second = true;
            show.Invoke(null, [() => { boxes++; second = (bool)show.Invoke(null, [() => { boxes++; }])!; }]);
            bool later = (bool)show.Invoke(null, [() => { boxes++; }])!;
            return (boxes, second, later);
        });

        Assert.Equal(2, shown);
        Assert.False(nested);
        Assert.True(again);
    }

    private sealed class QuietHost : IScriptHost
    {
        public void BeginScript() { }
        public Task RunActionAsync(ScriptAction action) => Task.CompletedTask;
        public IReadOnlyList<ViewState> DescribeViews() => [];
        public IEnumerable<(string Name, Func<Task<System.Windows.FrameworkElement?>> Show)> Pictures() => [];
        public string DescribeWork() => "nothing";
        public void Close() { }
    }

    [Fact]
    public async Task AWarningFromTheStartIsInTheDumpOfTheScript()
    {
        string script = Path.Combine(_folder, "actions.json"), dump = Path.Combine(_folder, "state.json");
        File.WriteAllText(script, """{"actions":[{"do":"wait","value":0}]}""");

        await Sta.RunAsync(() => ScriptRunner.RunAsync(new QuietHost(), script, dump, startWarning: "The timing log could not be opened."));

        using var report = JsonDocument.Parse(File.ReadAllText(dump));
        Assert.Contains("The timing log could not be opened.", report.RootElement.GetRawText());
    }
}

using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The dialogs that start loading when they are built give that load as a task, which ends once what it loads is shown:
/// the Parquet import's plates, the reference dialog's runs, the PCA loadings' UniProt outcome. A caller that awaits it
/// finds them there, with no wait of its own. The dialogs are built on the shared STA thread, never shown.
/// </summary>
public sealed class DialogLoadTaskTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("dialogloads");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task TheImportDialogsLoadingEndsWithItsPlatesListed()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("loads", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        SqlitePools.Release(project);

        var plates = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), _folder);
            try
            {
                await dialog.Loading;
                return dialog.Plates.Select(p => p.PlateName).ToArray();
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(["Plate 1", "Plate 2"], plates);
    }

    [Fact]
    public async Task TheReferenceDialogsLoadingEndsWithItsRunsListed()
    {
        string report = Path.Combine(_folder, "reference.parquet");
        await SyntheticReport.WriteAsync(report, new[] { "a1", "a2", "b1" }.Select((r, i) => new ReportRow(r, "P1", "PEPTIDEA", 10 + i)).ToList());

        var (runs, shown) = await Sta.RunAsync(async () =>
        {
            var dialog = new ParquetReferenceLabelDialog(report);
            try
            {
                await dialog.Loading;
                return (dialog.AllRuns.Select(r => r.RunName).ToArray(), dialog.FilteredRuns.Count);
            }
            finally
            {
                dialog.Close();
            }
        });

        Assert.Equal(["a1", "a2", "b1"], runs);
        Assert.Equal(3, shown);
    }

    /// <summary>A stand-in for the network: it waits a little, as a real one does, then has P11111 and nothing else.</summary>
    private sealed class UniProtStandIn : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken);
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/P11111"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"primaryAccession":"P11111","uniProtkbId":"ONE_HUMAN"}""", Encoding.UTF8, "application/json"),
                };
            if (path.EndsWith("/search"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"results":[]}""", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task ThePcaDialogsLookupEndsWithItsOutcomeShown()
    {
        var names = new List<string> { "P11111", "P22222" };
        var loadings = new double[,] { { 0.8, 0.1 }, { -0.5, 0.7 } };

        string status = await Sta.RunAsync(async () =>
        {
            var dialog = new PcaLoadingsDialog(names, loadings, [0.6, 0.3], new UniProtService(new UniProtStandIn()));
            try
            {
                await dialog.Fetching;
                return ((TextBlock)dialog.FindName("FetchStatusText")).Text;
            }
            finally
            {
                dialog.Close();
            }
        });

        Assert.Equal("Loaded info for 1 protein; 1 not in UniProt", status);
    }

    [Fact]
    public async Task TheImportDialogsLoadingFaultsAndShowsAFailedRead()
    {
        string project = Path.Combine(_folder, "missing.db");
        string message = await Sta.RunAsync(async () =>
        {
            string shown = null;
            void OnMessage(AppMessage m)
            {
                if (m.Caption == "Error") shown = m.Text;
            }
            AppMessageBox.Recorded += OnMessage;
            try
            {
                var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), _folder);
                try
                {
                    await Assert.ThrowsAnyAsync<Exception>(() => dialog.Loading);
                    return shown;
                }
                finally
                {
                    dialog.Close();
                }
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
            }
        });
        SqlitePools.Release(project);

        Assert.Contains("Error loading data", message);
    }

    [Fact]
    public async Task TheReferenceDialogsLoadingFaultsAndShowsAFailedRead()
    {
        string message = await Sta.RunAsync(async () =>
        {
            string shown = null;
            void OnMessage(AppMessage m)
            {
                if (m.Caption == "Load Error") shown = m.Text;
            }
            AppMessageBox.Recorded += OnMessage;
            try
            {
                var dialog = new ParquetReferenceLabelDialog(Path.Combine(_folder, "missing.parquet"));
                try
                {
                    await Assert.ThrowsAnyAsync<Exception>(() => dialog.Loading);
                    return shown;
                }
                finally
                {
                    dialog.Close();
                }
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
            }
        });

        Assert.Contains("Error loading parquet file", message);
    }

    private sealed class FailingUniProt : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("network down"));
    }

    [Fact]
    public async Task ThePcaDialogsLookupFaultsAndShowsAFailedRead()
    {
        var names = new List<string> { "P11111" };
        var loadings = new double[,] { { 0.8, 0.1 } };

        string status = await Sta.RunAsync(async () =>
        {
            var dialog = new PcaLoadingsDialog(names, loadings, [0.6, 0.3], new UniProtService(new FailingUniProt()));
            try
            {
                await Assert.ThrowsAnyAsync<Exception>(() => dialog.Fetching);
                return ((TextBlock)dialog.FindName("FetchStatusText")).Text;
            }
            finally
            {
                dialog.Close();
            }
        });

        Assert.Contains("could not be fetched", status);
    }
}

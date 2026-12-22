using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The window's two classification requests, the automatic one of a load and the one the Explorer asks for when Cell Type
/// is chosen, share one request: with no data the Explorer's says so and the automatic one says nothing, and a request on
/// a loaded project shows its labels and clears a pending reclassify once it has made them. The window is hidden; its
/// message boxes are recorded.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ClassificationRequestTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("classificationrequest");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void RequestFromExplorer(MainWindow window) =>
        typeof(MainWindow).GetMethod("PeptideTicTab_CellTypePredictionsRequested", Private)!.Invoke(window, [window, EventArgs.Empty]);

    private static Task AutomaticPass(MainWindow window) =>
        (Task)typeof(MainWindow).GetMethod("AutoRunCellTypeClassificationAsync", Private)!.Invoke(window, [false, true, false])!;

    [Fact]
    public async Task WithNoDataTheExplorersRequestSaysSoAndTheAutomaticPassSaysNothing()
    {
        var explorerTexts = new List<string>();
        var automaticTexts = new List<string>();

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            var texts = explorerTexts;
            void OnMessage(AppMessage message) => texts.Add(message.Text);
            AppMessageBox.Recorded += OnMessage;   // raised on this thread, so only this test's messages
            try
            {
                RequestFromExplorer(window);
                Assert.True(await LoadProject.UntilAsync(() => explorerTexts.Count > 0), "The Explorer's request said nothing.");
                texts = automaticTexts;
                await AutomaticPass(window);
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
                window.Close();
            }
        });

        Assert.Equal(["No data loaded."], explorerTexts);
        Assert.Empty(automaticTexts);
    }

    [Fact]
    public async Task ARequestShowsTheProjectsLabelsAndClearsAPendingReclassify()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        int labelled = 0;
        bool pendingBefore = false, pendingAfter = true;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                await (Task)typeof(MainWindow).GetMethod("SetReclassifyPendingAsync", Private)!.Invoke(window, [true])!;
                var pending = typeof(MainWindow).GetMethod("ReclassifyPendingAsync", Private)!;
                pendingBefore = await (Task<bool>)pending.Invoke(window, [])!;

                RequestFromExplorer(window);
                Assert.True(await LoadProject.UntilAsync(async () => !await (Task<bool>)pending.Invoke(window, [])!),
                    "The request did not clear the pending reclassify.");
                Assert.True(await LoadProject.UntilAsync(() => (explorer.GetCellTypePredictions()?.Count ?? 0) == LoadProject.Runs),
                    "The request's labels did not reach the Explorer.");
                labelled = explorer.GetCellTypePredictions()!.Count;
                pendingAfter = await (Task<bool>)pending.Invoke(window, [])!;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.True(pendingBefore);
        Assert.False(pendingAfter);
        Assert.Equal(LoadProject.Runs, labelled);
    }
}

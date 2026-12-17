using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A load waits for the Explorer to read the project's embedding settings and confidence thresholds before it goes on:
/// when it classifies the project, the Explorer already holds the project's own values, even when the read yields as a
/// read from a slow disk does.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class LoadSettingsOrderTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("loadsettingsorder");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task TheExplorersSettingsAreInPlaceBeforeTheLoadClassifies()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        var db = new ProjectDatabaseService(project);
        await db.SetSettingAsync(ConfidenceThresholds.ShareKey, PersistedNumber.Write(0.37));
        await db.SetSettingAsync(ConfidenceThresholds.PercentileKey, PersistedNumber.Write(0.2));
        await new DimensionReductionSettings { NumPcaComponents = 12 }.SaveAsync(db);
        SqlitePools.Release(project);

        bool classified = false;
        ConfidenceThresholds thresholdsAtClassification = default;
        int? pcaComponentsAtClassification = null;
        var classifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                // The read yields for real and ends when the load classifies or after two seconds, whichever comes first:
                // a load that does not wait for it classifies first.
                typeof(PeptideTicControl).GetField("_loadEmbeddingSettings", Private)!.SetValue(explorer,
                    new Func<ProjectDatabaseService, Task<DimensionReductionSettings>>(async read =>
                    {
                        await Task.WhenAny(classifying.Task, Task.Delay(TimeSpan.FromSeconds(2)));
                        return await DimensionReductionSettings.LoadAsync(read);
                    }));
                typeof(MainWindow).GetField("_beforeLoadClassificationForTest", Private)!.SetValue(window, new Action(() =>
                {
                    if (classified)
                        return;
                    classified = true;
                    thresholdsAtClassification = explorer.ConfidenceThresholds;
                    // None until the project's settings are read.
                    pcaComponentsAtClassification = (typeof(PeptideTicControl).GetField("_dimRedSettings", Private)!
                        .GetValue(explorer) as DimensionReductionSettings)?.NumPcaComponents;
                    classifying.TrySetResult();
                }));

                await LoadProject.OpenAsync(window, project);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.True(classified, "The load did not classify the project.");
        Assert.Equal(0.37, thresholdsAtClassification.Share);
        Assert.Equal(0.2, thresholdsAtClassification.Percentile);
        Assert.Equal(12, pcaComponentsAtClassification);
    }
}

using System.Windows.Input;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>While a project loads, nothing in the menu bar and no shortcut can start a second load over it.</summary>
[Collection(TimingLogCollection.Name)]
public sealed class BusyGateTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("busygate");

    public void Dispose()
    {
        PerfLog.Stop();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [DataFact]
    public async Task F5DuringALoadStartsNoSecondLoadAndTheWholeMenuBarIsDisabled()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        string log = Path.Combine(_folder, "perf.log");

        bool loadWasRunning = false;
        string[] enabledDuringLoad = [];
        string[] disabledAfterLoad = [];
        bool reloadAllowedDuringLoad = true, reloadAllowedAfterLoad = false, keyStartedReload = false;

        PerfLog.Start(log);
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                Task open = ProjectWindow.OpenAsync(window, project);
                while (!window.IsLoadingProjectData && !open.IsCompleted)
                    await Task.Delay(5);
                loadWasRunning = window.IsLoadingProjectData;

                enabledDuringLoad = ProjectWindow.TopMenus(window).Where(m => m.IsEnabled)
                    .Select(m => m.Header?.ToString() ?? "?").ToArray();
                reloadAllowedDuringLoad = MainWindow.ReloadProjectDataCommand.CanExecute(null, window);
                ProjectWindow.PressKey(window, Key.F5);

                await open;
                // A reload the key press started runs on this thread and reaches its data load only after reading the
                // plates and the import list, so wait until no load has run for two seconds in a row.
                var quiet = System.Diagnostics.Stopwatch.StartNew();
                var limit = System.Diagnostics.Stopwatch.StartNew();
                while (quiet.Elapsed < TimeSpan.FromSeconds(2) && limit.Elapsed < TimeSpan.FromSeconds(90))
                {
                    if (window.IsLoadingProjectData)
                        quiet.Restart();
                    await Task.Delay(20);
                }

                disabledAfterLoad = ProjectWindow.TopMenus(window).Where(m => !m.IsEnabled)
                    .Select(m => m.Header?.ToString() ?? "?").ToArray();
                reloadAllowedAfterLoad = MainWindow.ReloadProjectDataCommand.CanExecute(null, window);

                // The key reaches the hidden window's bindings: once the load is over, F5 does start a reload.
                PerfLog.Stop();
                ProjectWindow.PressKey(window, Key.F5);
                keyStartedReload = window.IsBusy;
                var limitAfter = System.Diagnostics.Stopwatch.StartNew();
                while (window.IsBusy && limitAfter.Elapsed < TimeSpan.FromSeconds(90))
                    await Task.Delay(20);
            }
            finally
            {
                window.Close();
            }
        });
        PerfLog.Stop();

        Assert.True(loadWasRunning, "The data load had already finished before the key press; the test proved nothing.");
        string[] stages = File.ReadAllLines(log).Where(l => !l.StartsWith('#')).Select(l => l.Split('\t')[1]).ToArray();
        Assert.Equal(1, stages.Count(s => s == "open"));
        Assert.Equal(1, stages.Count(s => s == "load"));

        Assert.Empty(enabledDuringLoad);
        Assert.False(reloadAllowedDuringLoad, "F5 (Reload Project Data) could run during the load.");

        Assert.Empty(disabledAfterLoad);
        Assert.True(reloadAllowedAfterLoad, "F5 stayed disabled after the load ended.");
        Assert.True(keyStartedReload, "F5 pressed after the load started no reload, so the key press is not reaching the window.");
    }
}

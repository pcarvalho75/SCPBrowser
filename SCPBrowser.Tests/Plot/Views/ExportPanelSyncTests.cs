using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot.Views
{
    /// <summary>
    /// The export panel follows the project session: an export started while the panel is being built again, or after a
    /// change it has not taken yet, waits for the new content and never writes the earlier one; with no data it is
    /// refused; and a rebuild still reading the project that went does not fill the panel after a switch.
    /// </summary>
    public sealed class ExportPanelSyncTests : IDisposable
    {
        private readonly string _folder = TestData.NewScratchFolder("exportpanelsync");

        public void Dispose()
        {
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static ExportPanelContent Content(ProteomicsData data) => new(
            data, new HashSet<string>(), null!, null!, null!, new(), null!, null!, null!, null!, null!, null!, null);

        /// <summary>The runs of the data the panel holds now, from its state dump.</summary>
        private static IReadOnlyList<string> Held(ExportPLPControl panel) =>
            Sta.Run(() => panel.DescribeState().RunSets.TryGetValue("data", out var runs) ? runs : (IReadOnlyList<string>)[]);

        [Fact]
        public async Task ExportStartedWhileTheNewContentIsRead_WaitsForIt_AndNeverTakesTheEarlierOne()
        {
            var first = SyntheticProject.Create(10, 5, seed: 111);
            var second = SyntheticProject.Create(6, 5, seed: 112);
            var session = new ProjectSession(Path.Combine(_folder, "project.db"));
            var gate = new TaskCompletionSource();
            ProteomicsData current = first;
            var panel = Sta.Run(() => new ExportPLPControl());

            Sta.Run(() => panel.FollowSession(session, async () =>
            {
                var data = current;
                if (ReferenceEquals(data, second))
                    await gate.Task;   // the second read waits until the test lets it go
                return Content(data);
            }));
            Assert.True(await Sta.RunAsync(() => panel.RebuildNowAsync()));
            Assert.Equal(10, Held(panel).Count);

            // The data change; the panel has not taken it yet when an export asks for its content.
            current = second;
            Sta.Run(() => session.NotifyChanged(SessionChange.Data));
            var upToDate = Sta.Run(() => panel.WhenUpToDateAsync());
            Sta.WaitForIdle();
            Assert.False(upToDate.IsCompleted);
            Assert.True(Sta.Run(() => panel.IsRebuilding));

            gate.SetResult();
            Assert.True(await Sta.RunAsync(() => upToDate));
            Assert.Equal(6, Held(panel).Count);
            Assert.False(Sta.Run(() => panel.IsBehindSession));
        }

        [Fact]
        public async Task ExportWithNoData_IsRefused()
        {
            var session = new ProjectSession(Path.Combine(_folder, "project.db"));
            var panel = Sta.Run(() => new ExportPLPControl());
            Sta.Run(() => panel.FollowSession(session, () => Task.FromResult<ExportPanelContent>(null!)));

            Assert.False(await Sta.RunAsync(() => panel.WhenUpToDateAsync()));
            Assert.False(Sta.Run(() => panel.DescribeState().HasData));
        }

        [Fact]
        public async Task RebindingBeforeTheOldReadCompletes_StillBuildsTheCurrentPanel()
        {
            var session = new ProjectSession(Path.Combine(_folder, "project.db"));
            var oldRead = new TaskCompletionSource();
            var panel = Sta.Run(() => new ExportPLPControl());
            Sta.Run(() => panel.FollowSession(session, async () =>
            {
                await oldRead.Task;
                return Content(SyntheticProject.Create(8, 5, seed: 113));
            }));
            var obsolete = Sta.Run(() => panel.RebuildNowAsync());

            Sta.Run(() => panel.FollowSession(session,
                () => Task.FromResult(Content(SyntheticProject.Create(6, 5, seed: 114)))));
            var current = Sta.Run(() => panel.RebuildNowAsync());
            oldRead.SetResult();
            Assert.False(await Sta.RunAsync(() => obsolete));
            Assert.True(await Sta.RunAsync(() => current));
            Assert.Equal(6, Held(panel).Count);
        }

        [Fact]
        public async Task ARebuildOfTheProjectThatWent_DoesNotFillThePanelAfterTheSwitch()
        {
            var session = new ProjectSession(Path.Combine(_folder, "project.db"));
            var gate = new TaskCompletionSource();
            var panel = Sta.Run(() => new ExportPLPControl());
            Sta.Run(() => panel.FollowSession(session, async () =>
            {
                await gate.Task;
                return Content(SyntheticProject.Create(8, 5, seed: 113));
            }));

            var rebuild = Sta.Run(() => panel.RebuildNowAsync());
            Sta.Run(() => panel.ResetForProjectSwitch());
            gate.SetResult();

            Assert.False(await Sta.RunAsync(() => rebuild));
            Assert.False(Sta.Run(() => panel.DescribeState().HasData));
            Assert.Empty(Held(panel));
        }
    }
}

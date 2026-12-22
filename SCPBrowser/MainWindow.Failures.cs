using System;
using System.Threading.Tasks;
using System.Windows;

namespace SCPBrowser
{
    /// <summary>
    /// What the window does when a step no caller waits for fails: an event handler, a refresh after a filter pass. Every
    /// such failure goes through here, so that none is seen by a debugger only (Debug.WriteLine is left out of a Release
    /// build).
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>
        /// Writes the failure to the error log and tells the user. <paramref name="what"/> says, in full sentences, what was
        /// not done and what the window shows now. A failure of work done for <paramref name="session"/> goes to the log
        /// only once that project is no longer the open one, and work overtaken by newer work (cancelled) did not fail.
        /// </summary>
        private void ReportFailure(ProjectSession? session, string what, Exception ex)
        {
            if (ex is OperationCanceledException)
                return;
            string log = App.WriteErrorLog(ex, what);
            if (session != null && !IsCurrent(session))
                return;
            // One error at a time: what fails while one is on screen is in the log.
            App.ShowErrorOnce(() => MessageBox.Show(
                $"{what}\n\n{ex.GetBaseException().Message}" + (log.Length > 0 ? $"\n\nThe details are in:\n{log}" : ""),
                "SCP Browser",
                MessageBoxButton.OK,
                MessageBoxImage.Warning));
        }

        /// <summary>Runs <paramref name="work"/> for an event handler and reports its failure (<see cref="ReportFailure"/>).</summary>
        private async Task ReportingFailuresAsync(string what, Func<Task> work)
        {
            var session = _session;
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                ReportFailure(session, what, ex);
            }
        }
    }
}

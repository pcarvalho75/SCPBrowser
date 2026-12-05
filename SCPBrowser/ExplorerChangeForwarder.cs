using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser
{
    /// <summary>
    /// Forwards an Explorer's changes to the project session open at that moment (see <see cref="ProjectSession.Changed"/>):
    /// a change of the runs it selects is a Selection change, and a change of its view, its colouring or its grey-dot
    /// setting is a View change. The Explorer reports its selection after every redraw with points, a resize included,
    /// so the selected runs are compared with the last ones the session was told about: a redraw that selects the same
    /// runs is no change, a legend tick, a lasso or an include box that changes them is one.
    /// </summary>
    public sealed class ExplorerChangeForwarder
    {
        private readonly PeptideTicControl _explorer;
        private readonly Func<ProjectSession?> _session;
        private ProjectSession? _toldSession;
        private HashSet<string> _toldRuns = new(StringComparer.Ordinal);

        public ExplorerChangeForwarder(PeptideTicControl explorer, Func<ProjectSession?> session)
        {
            _explorer = explorer ?? throw new ArgumentNullException(nameof(explorer));
            _session = session ?? throw new ArgumentNullException(nameof(session));
            explorer.SelectionChangedForBioTessera += (_, _) => SelectionReported();
            explorer.ViewModeComboBox.SelectionChanged += (_, _) => _session()?.NotifyChanged(SessionChange.View);
            explorer.ColorModeComboBox.SelectionChanged += (_, _) => _session()?.NotifyChanged(SessionChange.View);
            explorer.HideGreyDotsCheckBox.Checked += (_, _) => _session()?.NotifyChanged(SessionChange.View);
            explorer.HideGreyDotsCheckBox.Unchecked += (_, _) => _session()?.NotifyChanged(SessionChange.View);
        }

        /// <summary>The runs selected now, excluded runs left out (none selected is the empty set).</summary>
        private HashSet<string> SelectedRuns() =>
            new(_explorer.GetSelectedRunNames() ?? Enumerable.Empty<string>(), StringComparer.Ordinal);

        private void SelectionReported()
        {
            var session = _session();
            if (session == null)
                return;
            var runs = SelectedRuns();
            if (ReferenceEquals(session, _toldSession) && runs.SetEquals(_toldRuns))
                return;
            _toldSession = session;
            _toldRuns = runs;
            session.NotifyChanged(SessionChange.Selection);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser
{
    /// <summary>
    /// Project switches. The window's controls outlive every project, so each view that keeps anything of the open
    /// project (data, selections, colours, a database handle, an open panel) registers here what it clears when that
    /// project goes: when another project opens over it, or when it is closed. This is the one place a view does that.
    /// </summary>
    public partial class MainWindow
    {
        private readonly List<(string View, Action Reset)> _projectResets = new();

        /// <summary>
        /// Registers what <paramref name="view"/> clears when the open project goes. Resets run on the UI thread, in the
        /// order they were registered, after the old project's event handlers are detached and before the next
        /// project's session exists. A reset that throws does not stop the others; its error is kept in
        /// <see cref="ProjectResetErrors"/>.
        /// </summary>
        public void RegisterProjectReset(string view, Action reset)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(view);
            ArgumentNullException.ThrowIfNull(reset);
            _projectResets.Add((view, reset));
        }

        /// <summary>The views registered for a project switch, in the order their resets run.</summary>
        public IReadOnlyList<string> ProjectResetViews => _projectResets.Select(r => r.View).ToList();

        /// <summary>Errors of the resets of the last project switch ("view: message"); empty when all of them ran.</summary>
        public IReadOnlyList<string> ProjectResetErrors { get; private set; } = Array.Empty<string>();

        /// <summary>
        /// Forwards the Explorer's changes to the open session's versions (see <see cref="ProjectSession.Changed"/>): its
        /// selection (legend ticks, lasso, include boxes, threshold) and how it shows the cells (view, colouring, grey dots
        /// hidden). Wired once, in the constructor; each change goes to the session open at that moment.
        /// </summary>
        private void ForwardExplorerChangesToSession()
        {
            PeptideTicTab.SelectionChangedForBioTessera += (_, _) => _session?.NotifyChanged(SessionChange.Selection);
            PeptideTicTab.ViewModeComboBox.SelectionChanged += (_, _) => _session?.NotifyChanged(SessionChange.View);
            PeptideTicTab.ColorModeComboBox.SelectionChanged += (_, _) => _session?.NotifyChanged(SessionChange.View);
            PeptideTicTab.HideGreyDotsCheckBox.Checked += (_, _) => _session?.NotifyChanged(SessionChange.View);
            PeptideTicTab.HideGreyDotsCheckBox.Unchecked += (_, _) => _session?.NotifyChanged(SessionChange.View);
        }

        /// <summary>Runs every registered reset; called only when there is a project to leave.</summary>
        private void ResetViewsForProjectSwitch()
        {
            var errors = new List<string>();
            foreach (var (view, reset) in _projectResets)
            {
                try
                {
                    reset();
                }
                catch (Exception ex)
                {
                    errors.Add($"{view}: {ex.Message}");
                    System.Diagnostics.Debug.WriteLine($"[Project reset] {view}: {ex}");
                }
            }
            ProjectResetErrors = errors;
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace SCPBrowser
{
    /// <summary>
    /// The contract by which a view keeps up with the project session it shows: it follows one session, is behind when
    /// the session's version of a kind it shows has moved since the view last synced, and syncs (draws again from the
    /// session) on the session's <see cref="ProjectSession.Changed"/> when the view is shown, otherwise the next time it
    /// is shown. A view that is never opened costs nothing after a change, and a view that is opened is never behind.
    /// </summary>
    public sealed class SessionViewSync
    {
        private readonly FrameworkElement _view;
        private readonly SessionChange _kinds;
        private readonly Action _refresh;
        private ProjectSession? _session;
        private (long Data, long Predictions, long Selection, long View)? _synced;
        private readonly List<TabItem> _watchedTabs = new();
        private int _syncQueued;   // 1 while a sync waits on the view's thread

        /// <param name="view">The view; it is shown when it is visible on screen (see <see cref="IsShown"/>).</param>
        /// <param name="kinds">The kinds of change the view shows.</param>
        /// <param name="refresh">Draws the view again from the session; runs on the view's thread.</param>
        public SessionViewSync(FrameworkElement view, SessionChange kinds, Action refresh)
        {
            _view = view ?? throw new ArgumentNullException(nameof(view));
            _kinds = kinds;
            _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
            _view.IsVisibleChanged += (_, _) => SyncIfShown();
        }

        /// <summary>The session followed; null when none is.</summary>
        public ProjectSession? Session => _session;

        /// <summary>
        /// Follows <paramref name="session"/> (null: none) in place of the one followed before. The view is behind until
        /// it next syncs.
        /// </summary>
        public void Follow(ProjectSession? session)
        {
            if (_session != null)
                _session.Changed -= Session_Changed;
            _session = session;
            _synced = null;
            if (session != null)
            {
                session.Changed += Session_Changed;
                WatchEnclosingTabs();
            }
        }

        /// <summary>True when a session is followed and a version of the view's kinds moved since its last sync.</summary>
        public bool IsBehind => _session != null && _synced != Versions(_session);

        /// <summary>Draws the view again from the session if it is behind; does nothing otherwise.</summary>
        public void Sync()
        {
            if (IsBehind)
                Refresh();
        }

        /// <summary>
        /// Draws the view again from the session now, behind or not: for a change the session's versions do not count,
        /// such as new annotations. Does nothing when no session is followed.
        /// </summary>
        public void Refresh()
        {
            var session = _session;
            if (session == null)
                return;
            // Taken before the refresh: a change made while it runs leaves the view behind for the next sync.
            var versions = Versions(session);
            _refresh();
            if (ReferenceEquals(session, _session))
                _synced = versions;
        }

        /// <summary>Syncs now if the view is shown; otherwise the view syncs when it is shown.</summary>
        public void SyncIfShown()
        {
            if (IsShown(_view))
                Sync();
        }

        /// <summary>
        /// Whether <paramref name="view"/> is on screen. In a window laid out but never drawn (a scripted run), a view
        /// counts as shown when it would be visible if the window were shown: it and its parents are visible and each
        /// tab holding it is the selected one.
        /// </summary>
        public static bool IsShown(FrameworkElement view)
        {
            if (view.IsVisible)
                return true;
            if (Window.GetWindow(view) is not { } window || window.IsVisible)
                return false;
            for (DependencyObject? node = view; node != null && node != window; node = LogicalTreeHelper.GetParent(node))
            {
                if (node is UIElement element && element.Visibility != Visibility.Visible)
                    return false;
                if (node is TabItem tab && !tab.IsSelected)
                    return false;
            }
            return true;
        }

        private (long, long, long, long) Versions(ProjectSession session) => (
            _kinds.HasFlag(SessionChange.Data) ? session.DataVersion : 0,
            _kinds.HasFlag(SessionChange.Predictions) ? session.PredictionsVersion : 0,
            _kinds.HasFlag(SessionChange.Selection) ? session.SelectionVersion : 0,
            _kinds.HasFlag(SessionChange.View) ? session.ViewVersion : 0);

        // Raised on the thread that made the change, possibly inside a chain of other handlers: the sync is queued to
        // the view's thread behind the work in hand, and changes that arrive before it runs share one sync.
        private void Session_Changed(object? sender, SessionChangedEventArgs e)
        {
            if ((e.Kinds & _kinds) == 0 || !ReferenceEquals(sender, _session) || Interlocked.Exchange(ref _syncQueued, 1) == 1)
                return;
            _view.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Interlocked.Exchange(ref _syncQueued, 0);
                SyncIfShown();
            });
        }

        // In a window that is not drawn, selecting a tab changes no IsVisible: the tabs holding the view say when it is
        // shown.
        private void WatchEnclosingTabs()
        {
            for (DependencyObject? node = LogicalTreeHelper.GetParent(_view); node != null; node = LogicalTreeHelper.GetParent(node))
            {
                if (node is TabItem tab && !_watchedTabs.Contains(tab))
                {
                    _watchedTabs.Add(tab);
                    tab.AddHandler(Selector.SelectedEvent, new RoutedEventHandler((_, e) =>
                    {
                        if (ReferenceEquals(e.OriginalSource, tab))
                            SyncIfShown();
                    }));
                }
            }
        }
    }
}

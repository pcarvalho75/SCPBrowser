using System.Threading;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>What changed in a project session; one event may carry several kinds.</summary>
    [Flags]
    public enum SessionChange
    {
        None = 0,
        /// <summary>A filter pass ended: the filtered data, the cohort and the HVP results may all be new.</summary>
        Data = 1,
        /// <summary>The project's cell-type labels were replaced or cleared.</summary>
        Predictions = 2,
        /// <summary>Which cells the Explorer selects changed: a legend tick, the lasso, an include box, the threshold.</summary>
        Selection = 4,
        /// <summary>How the Explorer shows the cells changed: its view, its colouring, grey dots hidden or shown.</summary>
        View = 8,
    }

    /// <summary>The kinds of one change, with the session's versions after it.</summary>
    public sealed class SessionChangedEventArgs : EventArgs
    {
        public SessionChangedEventArgs(SessionChange kinds, long dataVersion, long predictionsVersion, long selectionVersion, long viewVersion)
        {
            Kinds = kinds;
            DataVersion = dataVersion;
            PredictionsVersion = predictionsVersion;
            SelectionVersion = selectionVersion;
            ViewVersion = viewVersion;
        }

        public SessionChange Kinds { get; }
        public long DataVersion { get; }
        public long PredictionsVersion { get; }
        public long SelectionVersion { get; }
        public long ViewVersion { get; }
    }

    /// <summary>
    /// One open project: its database file, the services that read and write it, the filter pipeline and the data
    /// loaded from it. The main window creates one when a project opens and drops it when the project closes, so that
    /// nothing belonging to one project can outlive it into the next. The project database is also the reference
    /// database (one file holds both).
    /// </summary>
    public sealed class ProjectSession
    {
        public ProjectSession(string projectDbPath)
        {
            ProjectPath = projectDbPath;
            Database = new ProjectDatabaseService(projectDbPath);
            Parquet = new ParquetDataService(projectDbPath);
            Plates = new PlateService(projectDbPath);
            CellTypes = new CellTypeClassificationService(projectDbPath);
            Filters = new DataFilterService();
            // The filter service raises this once per pass, after it has released its lock, so a view that answers by
            // reading the filtered data (or starting another pass) never waits on the pass that told it.
            Filters.FilteredDataChanged += (_, _) => NotifyChanged(SessionChange.Data);
        }

        private long _dataVersion, _predictionsVersion, _selectionVersion, _viewVersion;

        /// <summary>Bumped by one at the end of every filter pass.</summary>
        public long DataVersion => Interlocked.Read(ref _dataVersion);

        /// <summary>Bumped by one whenever <see cref="Predictions"/> is replaced or cleared.</summary>
        public long PredictionsVersion => Interlocked.Read(ref _predictionsVersion);

        /// <summary>Bumped by one whenever the Explorer's selection changes.</summary>
        public long SelectionVersion => Interlocked.Read(ref _selectionVersion);

        /// <summary>Bumped by one whenever the Explorer's view, colouring or grey-dot setting changes.</summary>
        public long ViewVersion => Interlocked.Read(ref _viewVersion);

        /// <summary>
        /// Raised once per change, after the versions of its kinds were bumped, on the thread that made the change and
        /// outside any lock of the session's services. A view that holds what it last drew can compare versions, so it
        /// refreshes when it is shown rather than at every event.
        /// </summary>
        public event EventHandler<SessionChangedEventArgs>? Changed;

        /// <summary>Bumps the version of each kind in <paramref name="kinds"/> by one and raises <see cref="Changed"/> once.</summary>
        public void NotifyChanged(SessionChange kinds)
        {
            if (kinds == SessionChange.None)
                return;
            long data = kinds.HasFlag(SessionChange.Data) ? Interlocked.Increment(ref _dataVersion) : DataVersion;
            long predictions = kinds.HasFlag(SessionChange.Predictions) ? Interlocked.Increment(ref _predictionsVersion) : PredictionsVersion;
            long selection = kinds.HasFlag(SessionChange.Selection) ? Interlocked.Increment(ref _selectionVersion) : SelectionVersion;
            long view = kinds.HasFlag(SessionChange.View) ? Interlocked.Increment(ref _viewVersion) : ViewVersion;
            Changed?.Invoke(this, new SessionChangedEventArgs(kinds, data, predictions, selection, view));
        }

        /// <summary>Full path of the project's project.db.</summary>
        public string ProjectPath { get; }

        /// <summary>Where the reference profiles live: the project database itself.</summary>
        public string ReferenceDatabasePath => ProjectPath;

        public ProjectDatabaseService Database { get; }
        public ParquetDataService Parquet { get; }
        public PlateService Plates { get; }
        public CellTypeClassificationService CellTypes { get; }
        public DataFilterService Filters { get; }

        /// <summary>
        /// The data the analyses start from (the runs as loaded, after the negative controls), as handed to the filter
        /// pipeline at the end of a load; null before the first load.
        /// </summary>
        public ProteomicsData? AnalysisData => Filters.OriginalData;

        /// <summary>The project's name as its database records it; null until read at open.</summary>
        public string? ProjectName { get; set; }

        /// <summary>True once the open has read the project's information; the window counts the project as open from then on.</summary>
        public bool IsOpen { get; set; }

        /// <summary>
        /// The cell-type labels of this project's runs that every view shows and exports, from the profile classifier or
        /// the marker classifier, keyed by run; null until the project's cells are classified.
        /// </summary>
        public Dictionary<string, CellTypePredictionResult>? Predictions
        {
            get => _predictions;
            set
            {
                if (ReferenceEquals(_predictions, value))
                    return;
                _predictions = value;
                NotifyChanged(SessionChange.Predictions);
            }
        }

        private Dictionary<string, CellTypePredictionResult>? _predictions;

        /// <summary>
        /// True once this session changed the data the cells are classified on (the negative controls, the contaminant
        /// list), until a classification has recomputed them. The project keeps the same mark in its settings, for a
        /// session that ends before that: the next one shows the stored calls and says that they were made before.
        /// </summary>
        public bool ReclassifyPending { get; set; }

        /// <summary>True from an import to the end of the load that follows it, which classifies the runs without a call.</summary>
        public bool ClassifyNewRuns { get; set; }

        /// <summary>The user asked to apply a change to the negative controls and rebuild the analyses now.</summary>
        public bool ReclassifyAfterBackgroundChange { get; set; }

        /// <summary>
        /// True while the stored labels of the marker classes come from data this session has changed since; the next time
        /// they are shown they are classified again first, also those too old to say what they were made from. A project
        /// opened again never is: its stored labels are shown as they are.
        /// </summary>
        public bool MarkerLabelsStale { get; set; }
    }
}

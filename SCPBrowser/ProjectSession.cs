using SCPBrowser.Services;

namespace SCPBrowser
{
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
        public Dictionary<string, CellTypePredictionResult>? Predictions { get; set; }
    }
}

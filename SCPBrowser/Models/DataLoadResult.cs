namespace SCPBrowser.Models
{
    /// <summary>How a load of the open project's data files ended.</summary>
    public enum DataLoadOutcome
    {
        /// <summary>The data was read and the analysis data built from it.</summary>
        Loaded,

        /// <summary>The project has no data file to read: no import, or none found on disk.</summary>
        Empty,

        /// <summary>Reading the files, or building the analysis data from them, failed.</summary>
        Failed,
    }

    /// <summary>
    /// The outcome of a load of the open project's data, with the error when it failed. After <see cref="DataLoadOutcome.Empty"/>
    /// or <see cref="DataLoadOutcome.Failed"/> no view holds any run of the project, and the caller says so to the user.
    /// </summary>
    public sealed record DataLoadResult(DataLoadOutcome Outcome, string? Error = null)
    {
        public static DataLoadResult Success { get; } = new(DataLoadOutcome.Loaded);

        public static DataLoadResult NoData { get; } = new(DataLoadOutcome.Empty);

        public static DataLoadResult Failure(string error) => new(DataLoadOutcome.Failed, error);
    }
}

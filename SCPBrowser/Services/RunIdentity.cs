using System;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The one rule for telling runs apart: run names are compared ordinally, as the project database compares them
    /// (raw_files.raw_file_name is unique under SQLite's binary collation). Two runs whose names differ only by case are
    /// two runs everywhere, so every dictionary and set keyed by run name uses <see cref="Comparer"/> (or the default
    /// string comparer, which is the same), never a comparer that ignores case.
    /// </summary>
    public static class RunIdentity
    {
        /// <summary>The comparer of run names.</summary>
        public static StringComparer Comparer => StringComparer.Ordinal;

        /// <summary>The comparison of run names.</summary>
        public const StringComparison Comparison = StringComparison.Ordinal;
    }
}

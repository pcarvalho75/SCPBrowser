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

        /// <summary>
        /// The extensions of the acquisition files and folders a run is named after: Thermo .raw, Bruker .d, mzML, mzXML,
        /// SCIEX .wiff and .wiff2, and .dia.
        /// </summary>
        private static readonly string[] AcquisitionExtensions = [".raw", ".d", ".mzML", ".mzXML", ".wiff", ".wiff2", ".dia"];

        /// <summary>
        /// A run's name without the folder and the acquisition file's extension it may carry: "D:\runs\x.raw", "x.d" and
        /// "x" are all "x". Orion and DIA-NN both name a run by its file's stem, but a name read from elsewhere may carry
        /// either, and a folder's name or an extension is no evidence about the cell a run holds. Names that are matched
        /// against something outside the project go through this; the stored name of a run is never changed by it.
        /// </summary>
        public static string CleanName(string? run)
        {
            string name = (run ?? "").Trim().TrimEnd('/', '\\');
            int folder = name.LastIndexOfAny(['/', '\\']);
            if (folder >= 0)
                name = name[(folder + 1)..];
            foreach (string extension in AcquisitionExtensions)
                if (name.Length > extension.Length && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    return name[..^extension.Length].Trim();
            return name.Trim();
        }
    }
}

namespace SCPBrowser.Services
{
    /// <summary>
    /// The one name of a run's summed signal (<see cref="ProteomicsData.TotalIonCurrentPerFile"/>) on every screen and in
    /// every export. The number adds up what the search quantified: a DIA-NN report's Precursor.Quantity, an Orion result's
    /// precursor amounts, or the values of a gene matrix. It is not a total ion current, the signal of all ions in the
    /// scans of the raw file, which no search result holds.
    /// </summary>
    public static class SummedSignal
    {
        /// <summary>Its name for a search result, as the Explorer's axis writes it.</summary>
        public const string PrecursorName = "Summed Precursor Quantity";

        /// <summary>Its name for a gene matrix, which has no precursors.</summary>
        public const string GeneMatrixName = "Total Intensity";

        /// <summary>Its name where a table or a list has room for two words.</summary>
        public const string ShortName = "Summed Quantity";

        /// <summary>What it is and what it is not, for a tooltip.</summary>
        public const string Explanation =
            "The quantities of the run's identified precursors added together (for a gene matrix, the sample's values). "
            + "It is not the total ion current of the raw file, which also holds the signal of everything that was not identified.";

        /// <summary>Its name for this kind of data.</summary>
        public static string Name(bool isGeneMatrix) => isGeneMatrix ? GeneMatrixName : PrecursorName;

        /// <summary>Its name for this kind of data, as the header of a column.</summary>
        public static string ColumnName(bool isGeneMatrix) => isGeneMatrix ? GeneMatrixName : ShortName;
    }
}

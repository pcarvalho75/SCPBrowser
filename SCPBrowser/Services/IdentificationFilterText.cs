namespace SCPBrowser.Services
{
    /// <summary>
    /// Which identifications the data as loaded hold, in words, for the sentences that say what a step was applied to.
    /// The reader records its confidence filter with the data; a gene matrix has none, and neither has a report without
    /// q-values. No sentence names a filter of its own.
    /// </summary>
    public static class IdentificationFilterText
    {
        /// <summary>"the data as loaded" with what its reader kept, such as "the data as loaded (1% FDR: ...)".</summary>
        public static string AsLoaded(ProteomicsData? data)
        {
            string kept = data == null ? "no data"
                : data.IsGeneMatrix ? "values as exported in the gene matrix, with no confidence filter of this program"
                : string.IsNullOrEmpty(data.IdentificationFilter) ? "no confidence filter recorded"
                : data.IdentificationFilter;
            return $"the data as loaded ({kept})";
        }
    }
}

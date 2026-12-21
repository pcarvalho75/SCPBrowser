namespace SCPBrowser.Services
{
    /// <summary>
    /// The protein filters one import was read with, as the data carries them for every run of that import
    /// (<see cref="ProteomicsData.FilterRecordPerFile"/>), so a text that states which filters apply to some runs can say
    /// it without reading a file again: the file the data was read from, its search engine, the filter values its options
    /// record (off included), the protein-group q-value column its reader found (null when the input has none), and
    /// whether the input names peptide sequences and counts co-eluting fragments. An import whose options record no filter
    /// (every import made before the filters) and a gene matrix have none.
    /// </summary>
    public sealed record ImportFilterRecord(string FileName, string Engine, ProteinFilterValues Values, string? QColumn,
        bool HasPeptideLists, bool HasFragmentCounts);
}

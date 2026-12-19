namespace SCPBrowser.Services
{
    /// <summary>
    /// What the protein values of the loaded data are, for the screens that show them: the reader's label for an
    /// Orion result (<see cref="ProteomicsData.ProteinQuantityLabel"/>). A DIA-NN report has no label, and its screens
    /// keep their wording.
    /// </summary>
    public static class ProteinValues
    {
        /// <summary>"Protein values: " and the label; empty when the data carries none.</summary>
        public static string Caption(ProteomicsData? data) =>
            string.IsNullOrEmpty(data?.ProteinQuantityLabel) ? string.Empty : "Protein values: " + data.ProteinQuantityLabel;

        /// <summary>
        /// <paramref name="note"/> followed by what a run's intensities are, for the window listing one run's proteins;
        /// the note alone when the data carries no label.
        /// </summary>
        public static string WithIntensity(string note, ProteomicsData? data) =>
            string.IsNullOrEmpty(data?.ProteinQuantityLabel) ? note : $"{note} Intensity: {data.ProteinQuantityLabel}.";
    }
}

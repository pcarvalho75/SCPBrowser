namespace SCPBrowser.Services
{
    /// <summary>
    /// The three protein filters of an import, as DIA2PLP defines them: a protein-group q-value cutoff (a group is kept when
    /// its lowest q-value across runs reaches it), a minimum number of distinct peptide sequences per group, and, for Orion
    /// results only, a minimum number of co-eluting fragments per identification. Off is -1, 1 and 0. An import's record
    /// keeps them in its options (<see cref="ImportOptions"/>); a record made before the filters holds none and reads as off.
    /// </summary>
    public sealed record ProteinFilterValues
    {
        /// <summary>The q-value cutoff that turns the q-value filter off.</summary>
        public const double QOff = -1;

        /// <summary>The lowest q-value cutoff, other than off.</summary>
        public const double MinimumQ = 0.001;

        /// <summary>The highest q-value cutoff.</summary>
        public const double MaximumQ = 1;

        /// <summary>The step of the q-value control's arrows.</summary>
        public const double QStep = 0.01;

        /// <summary>The minimum peptides at which no peptide minimum is enforced.</summary>
        public const int PeptidesOff = 1;

        /// <summary>The highest minimum of peptides.</summary>
        public const int MaximumMinimumPeptides = 50;

        /// <summary>The minimum fragments that turns the fragment filter off.</summary>
        public const int FragmentsOff = 0;

        /// <summary>The highest minimum of fragments.</summary>
        public const int MaximumMinimumFragments = 30;

        /// <summary>Every filter off: what an import made before the filters reads as.</summary>
        public static ProteinFilterValues Off { get; } = new(QOff, PeptidesOff, FragmentsOff);

        /// <summary>
        /// The values a new import starts with, DIA2PLP's defaults: protein-group q-value 0.01, no peptide minimum, at least
        /// 3 co-eluting fragments (Orion only).
        /// </summary>
        public static ProteinFilterValues NewImportDefaults { get; } = new(0.01, PeptidesOff, 3);

        /// <summary>
        /// The values; each outside its range throws <see cref="ArgumentOutOfRangeException"/>: the q-value is -1 or 0.001
        /// to 1, the peptides 1 to 50, the fragments 0 to 30.
        /// </summary>
        public ProteinFilterValues(double proteinGroupQ, int minimumPeptides, int minimumFragments)
        {
            if (!IsValidQ(proteinGroupQ))
                throw new ArgumentOutOfRangeException(nameof(proteinGroupQ), proteinGroupQ, "The protein-group q-value cutoff is -1 (off) or 0.001 to 1.");
            if (minimumPeptides is < PeptidesOff or > MaximumMinimumPeptides)
                throw new ArgumentOutOfRangeException(nameof(minimumPeptides), minimumPeptides, "The minimum peptides is 1 to 50.");
            if (minimumFragments is < FragmentsOff or > MaximumMinimumFragments)
                throw new ArgumentOutOfRangeException(nameof(minimumFragments), minimumFragments, "The minimum fragments is 0 to 30.");
            ProteinGroupQ = proteinGroupQ;
            MinimumPeptides = minimumPeptides;
            MinimumFragments = minimumFragments;
        }

        /// <summary>The protein-group q-value cutoff: -1 is off, otherwise 0.001 to 1.</summary>
        public double ProteinGroupQ { get; }

        /// <summary>The minimum distinct peptide sequences of a protein group: 1 enforces none, otherwise up to 50.</summary>
        public int MinimumPeptides { get; }

        /// <summary>The minimum co-eluting fragments of an Orion identification: 0 is off, otherwise up to 30.</summary>
        public int MinimumFragments { get; }

        /// <summary>Whether <paramref name="q"/> is a q-value cutoff: -1 (off) or 0.001 to 1.</summary>
        public static bool IsValidQ(double q) => q == QOff || q is >= MinimumQ and <= MaximumQ;

        /// <summary>Whether the q-value filter is on.</summary>
        public bool FiltersQ => ProteinGroupQ != QOff;

        /// <summary>Whether the peptide minimum is on.</summary>
        public bool FiltersPeptides => MinimumPeptides > PeptidesOff;

        /// <summary>Whether the fragment minimum is on (it applies to Orion results only).</summary>
        public bool FiltersFragments => MinimumFragments > FragmentsOff;

        /// <summary>Whether every filter is off.</summary>
        public bool IsOff => !FiltersQ && !FiltersPeptides && !FiltersFragments;

        /// <summary>Whether <paramref name="options"/> record any of the three values (off included); false for no options.</summary>
        public static bool IsRecordedIn(ImportOptions? options) =>
            options?.ProteinGroupQ != null || options?.MinimumPeptides != null || options?.MinimumFragments != null;

        /// <summary>The values <paramref name="options"/> record; each one they do not record (or no options) reads as off.</summary>
        public static ProteinFilterValues From(ImportOptions? options) =>
            new(options?.ProteinGroupQ ?? QOff, options?.MinimumPeptides ?? PeptidesOff, options?.MinimumFragments ?? FragmentsOff);

        /// <summary>
        /// <paramref name="options"/> recording these values for an import of <paramref name="engine"/>: all three for an
        /// Orion result; the q-value and the peptides for a DIA-NN report, whose fragment minimum stays unrecorded (DIA-NN
        /// reports no fragment count).
        /// </summary>
        public ImportOptions WriteTo(ImportOptions options, string engine) => options with
        {
            ProteinGroupQ = ProteinGroupQ,
            MinimumPeptides = MinimumPeptides,
            MinimumFragments = engine == SearchEngines.Orion ? MinimumFragments : null,
        };
    }
}

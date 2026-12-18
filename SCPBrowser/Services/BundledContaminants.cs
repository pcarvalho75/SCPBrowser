using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The contaminants bundled with the app, so the contaminant-ratio QC can fire without a user hand-ticking rows in a
    /// 3000-protein matrix: a deliberately conservative subset of cRAP. Skin keratins but NOT the epithelial cytokeratins
    /// K7/K8/K18/K19, which are real biology in cell lines; digestion enzymes; affinity reagents; and the serum and milk
    /// proteins that dominate FBS culture. Applying it is opt-in, every match is listed for confirmation, and nothing is
    /// excluded from the analysis until Apply Contaminants is pressed.
    /// <para>
    /// A protein group matches by its accessions, and, for the human proteins of the list, by gene name too: a search
    /// engine may name the same protein under another accession (Orion's results carry each group's genes). The other
    /// entries match by accession only, because their gene names (ALB, HBB, CA2 of cattle) are also those of human
    /// proteins that are real biology.
    /// </para>
    /// </summary>
    public static class BundledContaminants
    {
        /// <summary>Each bundled accession with its gene when the protein is human, else null.</summary>
        public static readonly IReadOnlyList<(string Accession, string? HumanGene)> Entries =
        [
            // Human skin/hair keratins (dust, handling)
            ("P04264", "KRT1"), ("P35908", "KRT2"), ("P19013", "KRT4"), ("P13647", "KRT5"), ("P02538", "KRT6A"), ("P04259", "KRT6B"),
            ("P35527", "KRT9"), ("P13645", "KRT10"), ("P13646", "KRT13"), ("P02533", "KRT14"), ("P08779", "KRT16"), ("Q04695", "KRT17"),
            // Digestion enzymes
            ("P00761", null), ("P00760", null), ("P00766", null), ("Q7M135", null),
            // Serum albumin (bovine, human)
            ("P02769", null), ("P02768", "ALB"),
            // Other abundant human serum/plasma carry-over
            ("P02787", "TF"), ("P01857", "IGHG1"), ("P01834", "IGKC"),
            // Bovine milk proteins (fetal bovine serum)
            ("P02662", null), ("P02663", null), ("P02666", null), ("P02668", null), ("P00711", null), ("P02754", null),
            // Other bovine carry-over
            ("P01966", null), ("P02070", null), ("P00921", null),
            // Affinity reagents
            ("P22629", null), ("P02701", null),
        ];

        public static readonly IReadOnlySet<string> Accessions =
            new HashSet<string>(Entries.Select(e => e.Accession), StringComparer.OrdinalIgnoreCase);

        public static readonly IReadOnlySet<string> HumanGenes =
            new HashSet<string>(Entries.Where(e => e.HumanGene != null).Select(e => e.HumanGene!), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Whether <paramref name="proteinGroup"/>, whose genes are <paramref name="genes"/> (each may be ';'-joined),
        /// is on the list.
        /// </summary>
        public static bool Matches(string proteinGroup, IEnumerable<string?> genes) =>
            AccessionTokens(proteinGroup).Any(Accessions.Contains)
            || genes.Where(g => !string.IsNullOrEmpty(g))
                    .SelectMany(g => g!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .Any(HumanGenes.Contains);

        /// <summary>
        /// Yields the accession-like tokens of a protein group, plus the base form of any isoform suffix, so
        /// that 'sp|P02768|ALBU_HUMAN' and 'P02768-2' both match a bare 'P02768'.
        /// </summary>
        public static IEnumerable<string> AccessionTokens(string proteinGroup)
        {
            foreach (var part in proteinGroup.Split(new[] { ';', '|', ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = part.Trim();
                if (token.Length == 0)
                    continue;

                yield return token;

                int dash = token.IndexOf('-');
                if (dash > 0)
                    yield return token.Substring(0, dash);
            }
        }
    }
}

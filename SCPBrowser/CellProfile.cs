using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser
{
    /// <summary>
    /// Represents an aggregated gene expression profile for a specific cell type
    /// </summary>
    public class CellTypeProfile
    {
        /// <summary>
        /// The name of the cell type (e.g., "Neuron", "T Cell")
        /// </summary>
        public string CellType { get; set; }

        /// <summary>
        /// Number of individual cells that contributed to this profile
        /// </summary>
        public int CellCount { get; set; }

        /// <summary>
        /// Gene expression profile: gene name -> median expression value
        /// Only stores genes that are expressed (non-zero) in this cell type.
        /// Gene names are compared with <see cref="GeneNameUtility.Comparer"/> (case does not matter).
        /// </summary>
        public Dictionary<string, double> MedianExpression { get; set; } = new Dictionary<string, double>(GeneNameUtility.Comparer);

        /// <summary>
        /// Percentage of cells expressing each gene: gene name -> percentage (0-1)
        /// </summary>
        public Dictionary<string, double> PercentExpressing { get; set; } = new Dictionary<string, double>(GeneNameUtility.Comparer);

        /// <summary>
        /// Optional: Mean expression (less robust than median but useful for some analyses)
        /// </summary>
        public Dictionary<string, double> MeanExpression { get; set; } = new Dictionary<string, double>(GeneNameUtility.Comparer);

        /// <summary>
        /// Total number of unique genes expressed in this cell type (median > 0)
        /// </summary>
        public int TotalGenesExpressed => MedianExpression.Count(kv => kv.Value > 0);
    }

    /// <summary>
    /// Metadata about aggregation of cell types
    /// </summary>
    public class CellTypeMetadata
    {
        /// <summary>The <see cref="CellCount"/> of a cell type whose reference does not say how many cells it has.</summary>
        public const int CellsNotRecorded = 0;

        public string CellType { get; set; }

        /// <summary>The cells the profile was made from; <see cref="CellsNotRecorded"/> when the reference does not say.</summary>
        public int CellCount { get; set; }

        /// <summary>The number of cells for a screen: "1,234", or "not recorded".</summary>
        public string CellCountText => CellCount == CellsNotRecorded ? "not recorded" : CellCount.ToString("N0");

        /// <summary>The number of cells in words: "1,234 cells", or "cells not recorded".</summary>
        public string CellsText => CellCount == CellsNotRecorded ? "cells not recorded" : $"{CellCount:N0} cells";

        public int GenesExpressed { get; set; }
        public string BatchInfo { get; set; }
        public string AgeRange { get; set; }
        public double PriorWeight { get; set; } = 1.0;

        /// <summary>Whether the cell type is a candidate in classification (its check box in the reference browser).</summary>
        public bool IsIncluded { get; set; } = true;
    }
}
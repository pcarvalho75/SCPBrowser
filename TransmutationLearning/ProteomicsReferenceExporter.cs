using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace TransmutationLearning
{
    /// <summary>
    /// Exports proteomics reference to .pref file format
    /// </summary>
    public class ProteomicsReferenceExporter
    {
        /// <summary>
        /// Build a proteomics reference from feature selection results. Everything the file states about its origin comes
        /// from the result itself, never from what the window shows now.
        /// </summary>
        public ProteomicsReference BuildReference(FeatureSelectionResult featureResult)
        {
            var reference = new ProteomicsReference();
            var source = featureResult.Source;
            var cellTypes = source.CellTypes.ToList();

            // Build metadata
            reference.Metadata = new ProteomicsReferenceMetadata
            {
                Version = "1.0",
                GeneratedBy = "TransmutationLearning",
                GeneratedDate = DateTime.Now,
                SourceDataset = source.DataFile,
                ClassificationSource = source.ClassificationFile,
                DeltaThreshold = source.DeltaThreshold,
                TotalCellsRetained = source.CellCount,
                CellsUnassigned = source.CellsUnassigned,
                FeatureCount = featureResult.TotalMarkersSelected,
                CellTypes = cellTypes,
                SelectionCriteria = FormatCriteria(featureResult.Criteria),
                // Distillation info
                DistillationApplied = source.DistillationApplied,
                DistillationSensitivity = source.DistillationSensitivity,
                CellsReclassified = source.CellsReclassified
            };

            // Copy marker stats
            reference.MarkerStats = featureResult.SelectedMarkers.ToList();

            // Build expression and detection matrices
            foreach (var marker in featureResult.SelectedMarkers)
            {
                var exprRow = new Dictionary<string, double>();
                var detRow = new Dictionary<string, double>();

                foreach (var cellType in cellTypes)
                {
                    // A type that never detects the marker has a detection of 0 and no expression, which is not one of 0.
                    var metrics = marker.CellTypeMetrics[cellType];
                    detRow[cellType] = metrics.DetectionRate;
                    if (metrics.DetectedCount > 0)
                        exprRow[cellType] = metrics.MedianExpression;
                }

                reference.ExpressionMatrix[marker.ProteinName] = exprRow;
                reference.DetectionMatrix[marker.ProteinName] = detRow;
            }

            return reference;
        }

        /// <summary>
        /// Export reference to .pref file. The file is the same on every Windows: its numbers and dates are written in the
        /// invariant culture (a decimal point, no thousands separator).
        /// </summary>
        public void Export(ProteomicsReference reference, string filePath) => File.WriteAllText(filePath, Format(reference));

        internal static string Format(ProteomicsReference reference)
        {
            var sb = new StringBuilder();
            void Line(FormattableString text) => sb.AppendLine(FormattableString.Invariant(text));

            // Write header/metadata
            sb.AppendLine("##PROTEOMICS_REFERENCE_FORMAT");
            sb.AppendLine("##MarkerPanel:TRUE"); // SCPBrowser then judges a cell by its share of the panel, not of its own genes
            Line($"##Version:{reference.Metadata.Version}");
            Line($"##GeneratedBy:{reference.Metadata.GeneratedBy}");
            Line($"##GeneratedDate:{reference.Metadata.GeneratedDate:yyyy-MM-dd HH:mm:ss}");
            Line($"##SourceDataset:{reference.Metadata.SourceDataset}");
            Line($"##ClassificationSource:{reference.Metadata.ClassificationSource}");
            Line($"##DeltaThreshold:{reference.Metadata.DeltaThreshold:F4}");
            Line($"##TotalCellsRetained:{reference.Metadata.TotalCellsRetained}");
            Line($"##FeatureCount:{reference.Metadata.FeatureCount}");
            Line($"##CellTypes:{string.Join("\t", reference.Metadata.CellTypes)}"); // a name may hold a comma, but no tab
            Line($"##SelectionCriteria:{reference.Metadata.SelectionCriteria}");
            Line($"##DistillationApplied:{reference.Metadata.DistillationApplied}");
            if (reference.Metadata.DistillationApplied)
            {
                Line($"##DistillationSensitivity:{reference.Metadata.DistillationSensitivity:F2}");
                Line($"##CellsReclassified:{reference.Metadata.CellsReclassified}");
                Line($"##CellsUnassigned:{reference.Metadata.CellsUnassigned}");
            }
            sb.AppendLine();

            var cellTypes = reference.GetOrderedCellTypes();
            var proteins = reference.GetOrderedProteins();

            // Write expression matrix section
            sb.AppendLine("##SECTION:EXPRESSION");
            sb.AppendLine($"Protein\t{string.Join("\t", cellTypes)}");

            foreach (var protein in proteins)
            {
                var values = cellTypes.Select(ct =>
                    reference.ExpressionMatrix[protein].TryGetValue(ct, out var v)
                        ? v.ToString("F4", CultureInfo.InvariantCulture)
                        : "");
                sb.AppendLine($"{protein}\t{string.Join("\t", values)}");
            }

            sb.AppendLine();

            // Write detection matrix section
            sb.AppendLine("##SECTION:DETECTION");
            sb.AppendLine($"Protein\t{string.Join("\t", cellTypes)}");

            foreach (var protein in proteins)
            {
                var values = cellTypes.Select(ct =>
                    reference.DetectionMatrix[protein].TryGetValue(ct, out var v)
                        ? v.ToString("F4", CultureInfo.InvariantCulture)
                        : "0.0000");
                sb.AppendLine($"{protein}\t{string.Join("\t", values)}");
            }

            sb.AppendLine();

            // Write marker statistics section
            sb.AppendLine("##SECTION:MARKER_STATS");
            sb.AppendLine("Protein\tProteinGroups\tBestCellType\tSpecificityDelta\tWeightedScore\tKW_H\tKW_pValue\tDetection_pValue\tqValue\tBestDetection\tBestTypeCells");

            foreach (var protein in proteins)
            {
                var stat = reference.MarkerStats.FirstOrDefault(m => m.ProteinName == protein);
                if (stat != null)
                {
                    sb.AppendLine(string.Join("\t",
                        stat.ProteinName,
                        stat.ProteinGroups,
                        stat.BestCellType,
                        stat.SpecificityDelta.ToString("F4", CultureInfo.InvariantCulture),
                        stat.WeightedSpecificityScore.ToString("F4", CultureInfo.InvariantCulture),
                        stat.KruskalWallisH.ToString("F4", CultureInfo.InvariantCulture),
                        stat.KruskalWallisPValue.ToString("E4", CultureInfo.InvariantCulture),
                        stat.DetectionPValue.ToString("E4", CultureInfo.InvariantCulture),
                        stat.QValue.ToString("E4", CultureInfo.InvariantCulture),
                        stat.BestCellTypeDetection.ToString("F4", CultureInfo.InvariantCulture),
                        stat.BestTypeCells.ToString(CultureInfo.InvariantCulture)));
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// Format criteria for metadata
        /// </summary>
        private static string FormatCriteria(FeatureSelectionCriteria criteria)
        {
            if (criteria == null)
                return "default";

            var parts = new List<string>();

            if (criteria.MaxQValue < 1)
                parts.Add(FormattableString.Invariant($"q<={criteria.MaxQValue}"));

            if (criteria.MinDetectionRate > 0)
                parts.Add(FormattableString.Invariant($"det>={criteria.MinDetectionRate * 100:0}%"));

            if (criteria.MinSpecificityDelta > 0)
                parts.Add(FormattableString.Invariant($"delta>={criteria.MinSpecificityDelta:F2}"));

            if (criteria.RequireEnoughCells)
                parts.Add($"cells>={FeatureSelectionCriteria.EnoughCells}");

            return parts.Count > 0 ? string.Join(";", parts) : "none";
        }
    }
}

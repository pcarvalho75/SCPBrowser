using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Models
{
    /// <summary>A user-defined cell class identified purely by a set of marker genes (no expression profile).</summary>
    public class MarkerClass : System.ComponentModel.INotifyPropertyChanged
    {
        public string Name { get; set; } = "";
        public string? Color { get; set; }

        /// <summary>Whether the whole class participates in classification. A disabled class is skipped entirely.</summary>
        public bool Enabled { get; set; } = true;

        public List<string> Genes { get; set; } = new();

        /// <summary>Markers the user has switched off for this class (per-class). Disabled markers are excluded from scoring but still shown in diagnostics.</summary>
        public HashSet<string> DisabledGenes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The genes actually used for scoring (Genes minus DisabledGenes).</summary>
        public IEnumerable<string> EnabledGenes => Genes.Where(g => !DisabledGenes.Contains(g));

        /// <summary>Switches a marker of this class on or off; the caption, which counts the markers in use, follows.</summary>
        public void SetMarkerEnabled(string gene, bool enabled)
        {
            if (enabled) DisabledGenes.Remove(gene);
            else DisabledGenes.Add(gene);
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Caption)));
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        /// <summary>The name with the markers in use and in all, as the class list shows it.</summary>
        public string Caption => ToString();

        public override string ToString() => $"{Name} ({Genes.Count(g => !DisabledGenes.Contains(g))}/{Genes.Count} markers)";
    }

    /// <summary>The marker-based class a cell was assigned to, with its score and how many markers were found.</summary>
    public class MarkerAssignment
    {
        public string ClassName { get; set; } = CellTypePredictionResult.Unassigned;

        /// <summary>Raw additive marker score. Unbounded - used to rank classes, never as a probability.</summary>
        public double Score { get; set; }

        /// <summary>
        /// Score expressed as a fraction of the maximum attainable for the winning class's panel, so it lies in
        /// [0,1] and can be compared against the confidence threshold slider (whose axis is a probability).
        /// 1.0 means every marker in that panel was detected.
        /// </summary>
        public double Confidence { get; set; }

        public int MarkersFound { get; set; }

        /// <summary>The second-best eligible class, or null when only one class (or none) was eligible.</summary>
        public string? RunnerUp { get; set; }

        /// <summary>The runner-up's normalised score on the same 0 to 1 scale as <see cref="Confidence"/> (0 when none).</summary>
        public double RunnerUpConfidence { get; set; }
    }

    /// <summary>Diagnostics for a marker-classification run: per-class cell counts + per-marker statistics.</summary>
    public class MarkerClassDiagnostics
    {
        public int TotalCells { get; set; }
        public List<ClassCount> ClassCounts { get; set; } = new();
        public List<MarkerStat> Markers { get; set; } = new();
    }

    /// <summary>Number of cells assigned to one class.</summary>
    public class ClassCount
    {
        public string ClassName { get; set; } = "";
        public int CellCount { get; set; }
        public double Fraction { get; set; }
        public double Pct => Fraction * 100;                  // for the bar's ProgressBar.Value
        public string CountLabel => $"{CellCount}  ({Fraction * 100:0.0}%)";
    }

    /// <summary>
    /// Per-marker diagnostic row. <see cref="DetectionFraction"/> (prevalence across all cells) is the key to spotting
    /// a marker that's "taking over" — an abundant protein detected nearly everywhere. <see cref="ContributionFraction"/>
    /// shows how much the marker actually drove its class's assignments.
    /// </summary>
    public class MarkerStat
    {
        public string ClassName { get; set; } = "";
        public string Gene { get; set; } = "";
        public bool Enabled { get; set; } = true;

        public int DetectionCount { get; set; }       // cells where this gene was detected (any intensity)
        public double DetectionFraction { get; set; }  // detection prevalence across ALL cells (0..1)
        public int HighCount { get; set; }             // cells where this gene was HIGHLY expressed (drives scoring)
        public double HighFraction { get; set; }       // high-expression prevalence across ALL cells (0..1)
        public double Weight { get; set; }              // specificity weight used in scoring (enabled markers only)
        public int AssignedHits { get; set; }           // cells assigned to ClassName where this gene was detected
        public double AssignedFraction { get; set; }    // AssignedHits / ALL cells (0..1) — "cells this marker drove"
        public double ContributionFraction { get; set; }// AssignedHits / cells-assigned-to-ClassName (0..1)

        // Convenience for binding / display.
        public double DetectionPct => DetectionFraction * 100;  // for the prevalence bar's ProgressBar.Value
        public double AssignedPct => AssignedFraction * 100;    // for the contribution bar's ProgressBar.Value
        public string AssignedLabel => $"{AssignedHits} cells";
        public string DetectionPercent => $"{DetectionFraction * 100:0.0}%";
        public string ContributionPercent => $"{ContributionFraction * 100:0.0}%";
        public string WeightText => Enabled ? $"{Weight:0.00}" : "off";
        public string Label => $"{Gene}  ({ClassName})";
        public bool IsHighPrevalence => DetectionFraction >= 0.80; // probably too abundant to be informative
    }
}

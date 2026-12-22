using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>One protein as seen in the selected blanks of a scope.</summary>
    public sealed class BlankProteinStats
    {
        /// <summary>Selected blanks of the scope that detect the protein.</summary>
        public int Detections { get; internal set; }

        /// <summary>Detections over the number of selected blanks of the scope.</summary>
        public double Fraction { get; internal set; }

        /// <summary>The blank level (max or median intensity over the detecting blanks); NaN when none has an intensity.</summary>
        public double Level { get; internal set; } = double.NaN;
    }

    /// <summary>
    /// A set of runs and the selected blanks that apply to them: one plate, or the whole project.
    /// </summary>
    public sealed class BackgroundScope
    {
        /// <summary>The plate, or null for the whole project.</summary>
        public int? PlateId { get; internal set; }

        public string Name { get; internal set; } = "";

        /// <summary>The selected blanks the background of this scope is estimated from.</summary>
        public List<string> SelectedBlanks { get; internal set; } = new();

        /// <summary>
        /// The project's selected blanks standing in for plates that have fewer than the minimum number of selected
        /// blanks of their own, and for runs without a plate (per-plate scope only).
        /// </summary>
        public bool UsesProjectBlanks { get; internal set; }

        /// <summary>Every protein found in at least one of the selected blanks.</summary>
        public Dictionary<string, BlankProteinStats> BlankProteins { get; internal set; } = new(StringComparer.Ordinal);

        /// <summary>The proteins the frequency rule removes from every run of the scope (empty when the rule is off).</summary>
        public HashSet<string> FrequentProteins { get; internal set; } = new(StringComparer.Ordinal);

        /// <summary>The runs this scope applies to.</summary>
        public List<string> Runs { get; internal set; } = new();
    }

    /// <summary>Which runs are blanks, which are selected, and the background of every run's scope.</summary>
    public sealed class BackgroundRemovalPlan
    {
        public NegativeControlSettings Settings { get; internal set; } = new();

        /// <summary>Every run of a negative-control condition in the data.</summary>
        public HashSet<string> BlankRuns { get; internal set; } = new(StringComparer.Ordinal);

        /// <summary>The blank runs not left out, in data order.</summary>
        public List<string> SelectedBlanks { get; internal set; } = new();

        /// <summary>
        /// Blank runs excluded by hand in the Explorer (the excluded_runs table). They never estimate the background,
        /// whatever the blank checklist says: an excluded run is one the user judged bad.
        /// </summary>
        public HashSet<string> ManuallyExcludedBlanks { get; internal set; } = new(StringComparer.Ordinal);

        /// <summary>Plates with fewer than the minimum number of selected blanks, whose runs use all the selected blanks.</summary>
        public List<string> PlatesUsingProjectBlanks { get; internal set; } = new();

        public List<BackgroundScope> Scopes { get; internal set; } = new();

        /// <summary>The scope of every run of the data (empty when no blank is selected).</summary>
        public Dictionary<string, BackgroundScope> ScopeByRun { get; internal set; } = new(StringComparer.Ordinal);

        /// <summary>Runs whose plate has too few selected blanks, or no plate, and so use the project's selected blanks (per-plate scope only).</summary>
        public int RunsUsingProjectBlanks { get; internal set; }
    }

    /// <summary>What background removal does to one run.</summary>
    public sealed class RunRemovalSummary
    {
        public string Run { get; internal set; } = "";
        public int RawProteins { get; internal set; }
        public int KeptProteins { get; internal set; }
        public int RemovedByFrequency { get; internal set; }
        public int RemovedByIntensity { get; internal set; }
        public int RawPeptides { get; internal set; }
        public int KeptPeptides { get; internal set; }
        public bool IsBlank { get; internal set; }
    }

    /// <summary>The outcome of background removal over a whole dataset.</summary>
    public sealed class BackgroundRemovalResult
    {
        public BackgroundRemovalPlan Plan { get; internal set; } = new();

        /// <summary>Per run, the raw and kept protein and peptide counts (every run of the data, blanks included).</summary>
        public Dictionary<string, RunRemovalSummary> Runs { get; internal set; } = new(StringComparer.Ordinal);

        /// <summary>Protein measurements (protein in a run) removed by each rule, over the runs kept for analysis.</summary>
        public int MeasurementsRemovedByFrequency { get; internal set; }
        public int MeasurementsRemovedByIntensity { get; internal set; }
        public int MeasurementsTotal { get; internal set; }

        /// <summary>Proteins with a measurement in the analysed runs before removal and none after.</summary>
        public int ProteinsRemovedEverywhere { get; internal set; }

        /// <summary>Distinct proteins the frequency rule removes, over all scopes.</summary>
        public int FrequentProteins { get; internal set; }

        /// <summary>Blank runs left out of the analyses.</summary>
        public HashSet<string> ExcludedBlankRuns { get; internal set; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The proteins removed from each analysed run (runs that lost none are absent), for views that read per-cell
        /// values from the project database instead of the loaded data. Filled by Apply only.
        /// </summary>
        public Dictionary<string, HashSet<string>> RemovedProteinsPerRun { get; internal set; } = new(StringComparer.Ordinal);

        /// <summary>
        /// True when the protein is in the run in the data the analyses use: false for a protein removed as background,
        /// for a blank left out of the analyses, and for a pair or run the loaded data never had (a database written
        /// before the 1% FDR filter can hold such pairs, and none of them is in any analysis). Without a cleaned copy
        /// (no blank run loaded) nothing changes and every pair is kept.
        /// </summary>
        public bool Keeps(string run, string protein)
        {
            if (ExcludedBlankRuns.Contains(run))
                return false;
            if (Cleaned == null)
                return !(RemovedProteinsPerRun.TryGetValue(run, out var removed) && removed.Contains(protein));
            lock (_keptSets)
            {
                if (!_keptSets.TryGetValue(run, out var kept))
                {
                    kept = Cleaned.ProteinsPerFile.TryGetValue(run, out var proteins)
                        ? new HashSet<string>(proteins, StringComparer.Ordinal)
                        : new HashSet<string>(StringComparer.Ordinal);
                    _keptSets[run] = kept;
                }
                return kept.Contains(protein);
            }
        }

        private readonly Dictionary<string, HashSet<string>> _keptSets = new(StringComparer.Ordinal);

        /// <summary>
        /// One line for exports that must say the data were cleaned: the rule, the blanks it used and the measurements
        /// it removed, with numbers in invariant form whatever the machine's culture. Empty when nothing changed.
        /// </summary>
        public string ShortNote()
        {
            string description = Describe(CultureInfo.InvariantCulture);
            return description.Length == 0 ? string.Empty : "Negative controls: " + description;
        }

        /// <summary>
        /// The short form for a plot header: the rule and the measurements it removed, or that blank runs were left
        /// out; empty when the data are as loaded. Numbers in invariant form, since the header is saved with figures.
        /// </summary>
        public string HeaderTag()
        {
            var inv = CultureInfo.InvariantCulture;
            var parts = new List<string>();
            if (Removes)
                parts.Add(string.Format(inv, "background removed ({0}): {1:N0} of {2:N0} measurements",
                    RuleText(Plan.Settings, inv), MeasurementsRemovedByFrequency + MeasurementsRemovedByIntensity, MeasurementsTotal));
            if (ExcludedBlankRuns.Count > 0)
                parts.Add(Removes ? string.Format(inv, "{0:N0} blank run(s) left out", ExcludedBlankRuns.Count) : "blank runs left out");
            return string.Join(", ", parts);
        }

        /// <summary>The cleaned data; null when only the summary was asked for.</summary>
        public ProteomicsData? Cleaned { get; internal set; }

        // Removal on, with at least one selected blank to estimate the background from.
        private bool Removes => Plan.Settings.RemovesBackground && Plan.BlankRuns.Count > 0 && Plan.SelectedBlanks.Count > 0;

        /// <summary>One line for status bars and reports, with numbers in the machine's culture.</summary>
        public string Describe() => Describe(CultureInfo.CurrentCulture);

        /// <summary>One line naming the rule, the blanks it used and what it removed, with numbers in <paramref name="culture"/>.</summary>
        public string Describe(IFormatProvider culture)
        {
            var s = Plan.Settings;
            var parts = new List<string>();
            if (s.RemovesBackground)
            {
                if (Plan.BlankRuns.Count == 0)
                    parts.Add("the negative-control conditions have no loaded run, so nothing is removed");
                else if (Plan.SelectedBlanks.Count == 0)
                    parts.Add("background removal on, but no blank run is selected, so nothing is removed");
                else
                {
                    string byRule = s.UseFrequency && s.UseIntensity && !s.RequireBothRules
                        ? string.Format(culture, " ({0:N0} by frequency, {1:N0} by intensity)", MeasurementsRemovedByFrequency, MeasurementsRemovedByIntensity)
                        : "";
                    parts.Add(string.Format(culture,
                        "background removal on ({0}; {1:N0} blank run(s), {2}): {3:N0} of {4:N0} measurements removed{5}, {6:N0} protein(s) left with no measurement",
                        RuleText(s, culture), Plan.SelectedBlanks.Count, s.PerPlate ? "per plate" : "whole project",
                        MeasurementsRemovedByFrequency + MeasurementsRemovedByIntensity, MeasurementsTotal, byRule, ProteinsRemovedEverywhere));
                }
            }
            if (ExcludedBlankRuns.Count > 0)
                parts.Add(string.Format(culture, "{0:N0} blank run(s) left out of the analyses", ExcludedBlankRuns.Count));
            return string.Join("; ", parts);
        }

        /// <summary>
        /// The removal rule in words, for example "found in at least 50% of blanks and below 2x the max blank level":
        /// "and" when a measurement is removed only where both rules apply, "or" when either removes it.
        /// </summary>
        public static string RuleText(NegativeControlSettings s, IFormatProvider culture)
        {
            var rules = new List<string>();
            if (s.UseFrequency)
                rules.Add(string.Format(culture, "found in at least {0}% of blanks", (s.MinFraction * 100).ToString("0.##", culture)));
            if (s.UseIntensity)
                rules.Add(string.Format(culture, "below {0}x the {1} blank level", s.IntensityFactor.ToString("0.##", culture),
                    s.BlankLevel == BlankLevelStatistic.Max ? "max" : "median"));
            return string.Join(s.RequireBothRules ? " and " : " or ", rules);
        }
    }

    /// <summary>One protein of one run, and what background removal does to it.</summary>
    public sealed class RunProteinRow
    {
        public string Protein { get; internal set; } = "";
        public string Genes { get; internal set; } = "";
        public bool Removed { get; internal set; }
        /// <summary>Kept, or why it was removed.</summary>
        public string Status { get; internal set; } = "";
        /// <summary>The protein's intensity in the run (summed precursor quantity); null without one.</summary>
        public double? Intensity { get; internal set; }
        /// <summary>The protein's blank level in the run's scope; null when no selected blank detects it.</summary>
        public double? BlankLevel { get; internal set; }
        /// <summary>Intensity over blank level.</summary>
        public double? RunToBlank { get; internal set; }
        /// <summary>Selected blanks of the run's scope that detect the protein, and how many there are.</summary>
        public int BlankDetections { get; internal set; }
        public int SelectedBlanks { get; internal set; }
    }

    /// <summary>One row of the negative-control proteins table.</summary>
    public sealed class BlankProteinRow
    {
        public string Protein { get; internal set; } = "";
        public string Genes { get; internal set; } = "";
        public string Scope { get; internal set; } = "";
        public int BlankDetections { get; internal set; }
        public int SelectedBlanks { get; internal set; }
        public double BlankFraction { get; internal set; }
        public double BlankLevel { get; internal set; } = double.NaN;
        /// <summary>Non-blank runs of the scope that detect the protein.</summary>
        public int CellDetections { get; internal set; }
        public int CellRuns { get; internal set; }
        /// <summary>Median, over the non-blank runs that detect it, of the run intensity over the blank level.</summary>
        public double MedianCellToBlank { get; internal set; } = double.NaN;
        /// <summary>Non-blank runs where the protein is kept after removal.</summary>
        public int CellKept { get; internal set; }
        /// <summary>Removed (in every cell of the scope), Partly removed, Kept, or Not applied.</summary>
        public string Status { get; internal set; } = "";
    }

    /// <summary>
    /// Negative-control background removal. From the selected blank runs it estimates, per scope (a plate or the whole
    /// project), which proteins are background, then builds a cleaned copy of the loaded data in which those proteins
    /// (and the peptides seen only under them) are absent from the runs of the scope. The data passed in is never
    /// modified. The preview and the applied result come from the same per-run decision, so they cannot disagree.
    /// </summary>
    public static class BackgroundRemovalService
    {
        /// <summary>
        /// The negative-control settings a new project starts with. Background removal stays off until the user switches
        /// it on; once on, a measurement is removed only when its protein is found in at least half of the selected
        /// blanks AND the measurement is below twice the protein's highest blank level, so a cell with clearly more of a
        /// blank protein than any blank keeps it. A project with no saved negative-control settings (every project made
        /// before this default) keeps the defaults of <see cref="NegativeControlSettings"/>: the frequency rule alone.
        /// </summary>
        public static NegativeControlSettings NewProjectSettings() => new()
        {
            RemovalEnabled = false,
            UseFrequency = true,
            MinFraction = 0.5,
            UseIntensity = true,
            IntensityFactor = 2,
            RequireBothRules = true,
            BlankLevel = BlankLevelStatistic.Max
        };

        /// <summary>Saves <see cref="NewProjectSettings"/> into a project that was just created.</summary>
        public static Task SaveNewProjectSettingsAsync(ProjectDatabaseService db) => NewProjectSettings().SaveAsync(db);

        /// <summary>
        /// True when <paramref name="plan"/> estimates a background from blanks that a plan built with
        /// <paramref name="excludedRuns"/> as the runs excluded by hand would no longer select, or would select in
        /// addition: its estimate, and the cleaned data built from it, are then out of date. A plan that removes no
        /// background (or null, no negative control) never is.
        /// </summary>
        public static bool BlankSelectionChanges(BackgroundRemovalPlan? plan, IReadOnlySet<string> excludedRuns)
        {
            if (plan == null || !plan.Settings.RemovesBackground)
                return false;
            var leftOut = new HashSet<string>(plan.Settings.LeftOutRuns, StringComparer.Ordinal);
            var selected = new HashSet<string>(plan.SelectedBlanks, StringComparer.Ordinal);
            foreach (var blank in plan.BlankRuns)
            {
                bool wouldSelect = !excludedRuns.Contains(blank) && !leftOut.Contains(blank);
                if (wouldSelect != selected.Contains(blank))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Works out the blank runs, the selected blanks and the background of every scope.
        /// </summary>
        /// <param name="runToPlate">Plate of each run (runs without a plate use the project's blanks).</param>
        /// <param name="plateNames">Plate names for display; optional.</param>
        /// <param name="excludedRuns">Runs excluded by hand in the Explorer; a blank among them is never selected.</param>
        public static BackgroundRemovalPlan BuildPlan(ProteomicsData data, NegativeControlSettings settings,
            IReadOnlyDictionary<string, int>? runToPlate, IReadOnlyDictionary<int, string>? plateNames,
            IReadOnlySet<string>? excludedRuns = null)
        {
            var plan = new BackgroundRemovalPlan { Settings = settings.Clone() };
            if (data == null || settings.Conditions.Count == 0)
                return plan;

            var leftOut = new HashSet<string>(settings.LeftOutRuns, StringComparer.Ordinal);
            foreach (var run in data.RawFileNames)
            {
                if (!data.BiologicalConditionPerFile.TryGetValue(run, out var condition) || !settings.IsNegativeControl(condition))
                    continue;
                plan.BlankRuns.Add(run);
                if (excludedRuns != null && excludedRuns.Contains(run))
                    plan.ManuallyExcludedBlanks.Add(run);
                else if (!leftOut.Contains(run))
                    plan.SelectedBlanks.Add(run);
            }

            if (!settings.RemovesBackground || plan.SelectedBlanks.Count == 0)
                return plan;

            int? PlateOf(string run) => runToPlate != null && runToPlate.TryGetValue(run, out var id) ? id : null;
            string PlateName(int id) => plateNames != null && plateNames.TryGetValue(id, out var n) && !string.IsNullOrEmpty(n) ? n : $"Plate {id}";

            BackgroundScope? project = null;
            BackgroundScope ProjectScope()
            {
                if (project != null) return project;
                project = new BackgroundScope
                {
                    Name = settings.PerPlate ? "All selected blanks" : "Whole project",
                    SelectedBlanks = new List<string>(plan.SelectedBlanks)
                };
                Estimate(project, data, settings);
                plan.Scopes.Add(project);
                return project;
            }

            if (!settings.PerPlate)
            {
                var scope = ProjectScope();
                foreach (var run in data.RawFileNames)
                {
                    plan.ScopeByRun[run] = scope;
                    scope.Runs.Add(run);
                }
                return plan;
            }

            // A plate needs a minimum of its own selected blanks: with one blank, "found in X% of the blanks" means
            // "found in that blank", so a single blank would remove everything it holds (on a collaborator's iPSC plate, all
            // 166 of its proteins, 60 of which no clean blank of the other plate has). Below the minimum the plate
            // uses all the selected blanks, as a plate with none does.
            int minBlanks = Math.Max(1, settings.MinBlanksPerScope);
            var byPlate = new Dictionary<int, BackgroundScope>();
            foreach (var group in plan.SelectedBlanks.Where(b => PlateOf(b).HasValue).GroupBy(b => PlateOf(b)!.Value)
                         .Where(g => g.Count() >= minBlanks).OrderBy(g => g.Key))
            {
                var scope = new BackgroundScope { PlateId = group.Key, Name = PlateName(group.Key), SelectedBlanks = group.ToList() };
                Estimate(scope, data, settings);
                plan.Scopes.Add(scope);
                byPlate[group.Key] = scope;
            }

            foreach (var run in data.RawFileNames)
            {
                var plate = PlateOf(run);
                if (plate.HasValue && byPlate.TryGetValue(plate.Value, out var scope))
                {
                    plan.ScopeByRun[run] = scope;
                    scope.Runs.Add(run);
                }
                else
                {
                    var fallback = ProjectScope();
                    fallback.UsesProjectBlanks = true;
                    plan.ScopeByRun[run] = fallback;
                    fallback.Runs.Add(run);
                    plan.RunsUsingProjectBlanks++;
                    string name = plate.HasValue ? PlateName(plate.Value) : "Runs without a plate";
                    if (!plan.PlatesUsingProjectBlanks.Contains(name))
                        plan.PlatesUsingProjectBlanks.Add(name);
                }
            }
            return plan;
        }

        // Detections, fraction and blank level of every protein found in the scope's selected blanks.
        private static void Estimate(BackgroundScope scope, ProteomicsData data, NegativeControlSettings settings)
        {
            int n = scope.SelectedBlanks.Count;
            var intensities = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            foreach (var blank in scope.SelectedBlanks)
            {
                if (!data.ProteinsPerFile.TryGetValue(blank, out var proteins))
                    continue;
                foreach (var protein in proteins)
                {
                    if (!scope.BlankProteins.TryGetValue(protein, out var stats))
                    {
                        scope.BlankProteins[protein] = stats = new BlankProteinStats();
                        intensities[protein] = new List<double>();
                    }
                    stats.Detections++;
                    if (TryIntensity(data, protein, blank, out double value))
                        intensities[protein].Add(value);
                }
            }

            foreach (var (protein, stats) in scope.BlankProteins)
            {
                stats.Fraction = n > 0 ? stats.Detections / (double)n : 0;
                var values = intensities[protein];
                if (values.Count > 0)
                    stats.Level = settings.BlankLevel == BlankLevelStatistic.Max ? values.Max() : Median(values);
                // A small tolerance so "50% of 4 blanks" keeps 2 of 4 whatever the rounding of 0.5 * 4.
                if (settings.UseFrequency && stats.Fraction >= settings.MinFraction - 1e-9)
                    scope.FrequentProteins.Add(protein);
            }
        }

        private static bool TryIntensity(ProteomicsData data, string protein, string run, out double value)
        {
            value = 0;
            return data.ProteinQuantMatrix.TryGetValue(protein, out var row) && row.TryGetValue(run, out value);
        }

        private static double Median(List<double> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            int m = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[m] : (sorted[m - 1] + sorted[m]) / 2;
        }

        private enum Decision { Kept, Frequency, Intensity }

        // The one place a protein measurement is judged. Frequency: the protein is common in the scope's blanks.
        // Intensity: the measurement is below k times the protein's blank level; a protein with no blank intensity has
        // no level to fall below, and a measurement without a quantity cannot be shown to clear the bar. By default
        // either rule removes the measurement (frequency first). With RequireBothRules a frequent protein is removed
        // only where it is also below the bar, so a run with clearly more of it than any blank keeps it; a frequent
        // protein with no blank level is removed, as the frequency rule alone would.
        private static Decision Decide(ProteomicsData data, BackgroundScope? scope, NegativeControlSettings settings, string run, string protein)
        {
            if (scope == null)
                return Decision.Kept;
            bool frequent = scope.FrequentProteins.Contains(protein);
            bool requireBoth = settings.UseFrequency && settings.UseIntensity && settings.RequireBothRules;
            if (frequent && !requireBoth)
                return Decision.Frequency;
            if (!settings.UseIntensity || !scope.BlankProteins.TryGetValue(protein, out var stats) || double.IsNaN(stats.Level))
                return requireBoth && frequent ? Decision.Frequency : Decision.Kept;
            bool below = !TryIntensity(data, protein, run, out double value) || value < settings.IntensityFactor * stats.Level;
            if (requireBoth)
                return frequent && below ? Decision.Frequency : Decision.Kept;
            return below ? Decision.Intensity : Decision.Kept;
        }

        /// <summary>
        /// The blank proteins as the Negative Controls tab exports them: one CSV record per protein and scope, numbers
        /// invariant, a number that is not one left empty.
        /// </summary>
        public static string BlankProteinsCsv(IEnumerable<BlankProteinRow> rows)
        {
            var inv = CultureInfo.InvariantCulture;
            string N(double v) => double.IsNaN(v) ? "" : v.ToString("R", inv);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("protein,genes,plate,blank_detections,selected_blanks,blank_fraction,blank_level,cell_detections,cell_runs,median_cell_to_blank,cell_kept,status");
            foreach (var r in rows)
                sb.AppendLine(string.Join(",", TextEscape.CsvField(r.Protein), TextEscape.CsvField(r.Genes), TextEscape.CsvField(r.Scope),
                    r.BlankDetections.ToString(inv), r.SelectedBlanks.ToString(inv), N(r.BlankFraction), N(r.BlankLevel),
                    r.CellDetections.ToString(inv), r.CellRuns.ToString(inv), N(r.MedianCellToBlank), r.CellKept.ToString(inv),
                    TextEscape.CsvField(r.Status)));
            return sb.ToString();
        }

        /// <summary>Per-run counts and totals of what the plan removes, without building the cleaned data.</summary>
        public static BackgroundRemovalResult Summarize(ProteomicsData data, BackgroundRemovalPlan plan) => Run(data, plan, buildCopy: false);

        /// <summary>The cleaned copy of <paramref name="data"/> and the summary of what was removed.</summary>
        public static BackgroundRemovalResult Apply(ProteomicsData data, BackgroundRemovalPlan plan) => Run(data, plan, buildCopy: true);

        private static BackgroundRemovalResult Run(ProteomicsData data, BackgroundRemovalPlan plan, bool buildCopy)
        {
            var settings = plan.Settings;
            var result = new BackgroundRemovalResult { Plan = plan };
            bool removing = settings.RemovesBackground && plan.SelectedBlanks.Count > 0;
            bool excludeBlanks = settings.Conditions.Count > 0 && settings.ExcludeBlankRunsFromAnalysis;

            var keptRuns = new List<string>(data.RawFileNames.Count);
            foreach (var run in data.RawFileNames)
            {
                if (excludeBlanks && plan.BlankRuns.Contains(run))
                    result.ExcludedBlankRuns.Add(run);
                else
                    keptRuns.Add(run);
            }

            var cleaned = buildCopy ? new ProteomicsData
            {
                IsGeneMatrix = data.IsGeneMatrix,
                RowsAreProteinGroups = data.RowsAreProteinGroups,
                ContaminantIds = new HashSet<string>(data.ContaminantIds, StringComparer.OrdinalIgnoreCase),
                RawFileNames = keptRuns,
                IdentificationFilter = data.IdentificationFilter,
                ProteinQuantityLabel = data.ProteinQuantityLabel,
            } : null;

            // For the copy, the proteins kept in each analysed run (null: all of them); the basis of the matrix copy.
            var keptByRun = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
            var analysedBefore = new HashSet<string>(StringComparer.Ordinal);
            var analysedAfter = new HashSet<string>(StringComparer.Ordinal);
            var analysedRuns = new HashSet<string>(keptRuns, StringComparer.Ordinal);

            foreach (var run in data.RawFileNames)
            {
                var proteins = data.ProteinsPerFile.TryGetValue(run, out var p) ? p : Array.Empty<string>();
                var peptides = data.PeptidesPerFile.TryGetValue(run, out var q) ? q : Array.Empty<string>();
                plan.ScopeByRun.TryGetValue(run, out var scope);
                if (!removing) scope = null;

                var summary = new RunRemovalSummary
                {
                    Run = run,
                    IsBlank = plan.BlankRuns.Contains(run),
                    RawProteins = data.ProteinCountPerFile.TryGetValue(run, out var pc) ? pc : proteins.Length,
                    RawPeptides = data.PeptideCountPerFile.TryGetValue(run, out var qc) ? qc : peptides.Length
                };

                bool analysed = analysedRuns.Contains(run);
                var kept = new List<string>(proteins.Length);
                var removed = cleaned != null && analysed ? new List<string>() : null;
                double removedSignal = 0;   // in the unit of the run's total, which the protein matrix may not have
                foreach (var protein in proteins)
                {
                    switch (Decide(data, scope, settings, run, protein))
                    {
                        case Decision.Frequency:
                            summary.RemovedByFrequency++;
                            if (data.TryGetProteinSignal(run, protein, out var f)) removedSignal += f;
                            removed?.Add(protein);
                            break;
                        case Decision.Intensity:
                            summary.RemovedByIntensity++;
                            if (data.TryGetProteinSignal(run, protein, out var i)) removedSignal += i;
                            removed?.Add(protein);
                            break;
                        default:
                            kept.Add(protein);
                            break;
                    }
                }
                summary.KeptProteins = kept.Count;

                // The kept set is needed only to filter peptides and, for the copy, the matrix rows of a run that lost
                // proteins; a run that lost none keeps every row (null below means "all kept").
                bool anyRemoved = kept.Count != proteins.Length;
                string[] keptPeptides = peptides;
                HashSet<string>? keptSet = anyRemoved ? new HashSet<string>(kept, StringComparer.Ordinal) : null;
                if (anyRemoved && peptides.Length > 0)
                {
                    // A peptide stays while at least one protein group it was identified under is kept in this run.
                    // A peptide with no group on record (a row without a protein group) is not anyone's background.
                    data.PeptideProteinGroupsPerFile.TryGetValue(run, out var groupsOf);
                    var list = new List<string>(peptides.Length);
                    foreach (var peptide in peptides)
                    {
                        if (groupsOf == null || !groupsOf.TryGetValue(peptide, out var groups))
                        {
                            list.Add(peptide);
                            continue;
                        }
                        foreach (var g in groups)
                        {
                            if (keptSet!.Contains(g)) { list.Add(peptide); break; }
                        }
                    }
                    keptPeptides = list.ToArray();
                }
                // A gene matrix has no peptides: its "peptide" count is the detected-gene count.
                summary.KeptPeptides = data.IsGeneMatrix ? kept.Count
                    : anyRemoved ? keptPeptides.Length : summary.RawPeptides;
                result.Runs[run] = summary;

                if (!analysed)
                    continue;

                result.MeasurementsTotal += proteins.Length;
                result.MeasurementsRemovedByFrequency += summary.RemovedByFrequency;
                result.MeasurementsRemovedByIntensity += summary.RemovedByIntensity;
                analysedBefore.UnionWith(proteins);
                analysedAfter.UnionWith(kept);

                if (cleaned == null)
                    continue;
                keptByRun[run] = keptSet;
                if (anyRemoved)
                    result.RemovedProteinsPerRun[run] = new HashSet<string>(removed!, StringComparer.Ordinal);
                cleaned.ProteinsPerFile[run] = anyRemoved ? kept.ToArray() : proteins;
                // A gene matrix has no per-run peptide sets (the loader leaves them out, so distinct peptide counts
                // stay "unknown" rather than 0).
                if (!data.IsGeneMatrix)
                    cleaned.PeptidesPerFile[run] = keptPeptides;
                cleaned.ProteinCountPerFile[run] = anyRemoved ? kept.Count : summary.RawProteins;
                cleaned.PeptideCountPerFile[run] = summary.KeptPeptides;
                if (data.TotalIonCurrentPerFile.TryGetValue(run, out var tic))
                    cleaned.TotalIonCurrentPerFile[run] = anyRemoved ? Math.Max(0, tic - removedSignal) : tic;
                if (data.ProteinSignalPerFile.TryGetValue(run, out var signals))
                    cleaned.ProteinSignalPerFile[run] = !anyRemoved ? signals
                        : signals.Where(s => keptSet!.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
                if (data.TargetProteinRatioPerFile.TryGetValue(run, out var ratio))
                    cleaned.TargetProteinRatioPerFile[run] = ratio;
                if (data.BiologicalConditionPerFile.TryGetValue(run, out var condition))
                    cleaned.BiologicalConditionPerFile[run] = condition;
                if (data.PeptideProteinGroupsPerFile.TryGetValue(run, out var map))
                    cleaned.PeptideProteinGroupsPerFile[run] = map;
                foreach (var peptide in keptPeptides)
                    cleaned.AllPeptideSequences.Add(peptide);
            }

            result.ProteinsRemovedEverywhere = analysedBefore.Count(p => !analysedAfter.Contains(p));
            result.FrequentProteins = plan.Scopes.SelectMany(s => s.FrequentProteins).Distinct(StringComparer.Ordinal).Count();

            if (cleaned != null)
            {
                // The matrix keeps the loader's protein order; a row holds the analysed runs where the protein is kept.
                // A protein kept in some run gets a row even if it has no quantity there, as the loader does.
                foreach (var (protein, row) in data.ProteinQuantMatrix)
                {
                    if (!analysedAfter.Contains(protein))
                        continue;
                    var newRow = new Dictionary<string, double>();
                    foreach (var (run, value) in row)
                    {
                        if (keptByRun.TryGetValue(run, out var keptSet) && (keptSet == null || keptSet.Contains(protein)))
                            newRow[run] = value;
                    }
                    cleaned.ProteinQuantMatrix[protein] = newRow;
                }
                foreach (var (protein, genes) in data.ProteinToGeneMap)
                {
                    if (analysedAfter.Contains(protein))
                        cleaned.ProteinToGeneMap[protein] = genes;
                }
                cleaned.TotalRawFiles = cleaned.RawFileNames.Count;
                cleaned.TotalProteinGroups = cleaned.ProteinQuantMatrix.Count;
                cleaned.TotalPeptides = data.IsGeneMatrix ? cleaned.TotalProteinGroups : cleaned.AllPeptideSequences.Count;
                foreach (string run in cleaned.RawFileNames)
                {
                    if (data.ParallaxAddedPerFile.TryGetValue(run, out int added))
                        cleaned.ParallaxAddedPerFile[run] = added;
                    if (data.ParallaxExcludedRuns.Contains(run))
                        cleaned.ParallaxExcludedRuns.Add(run);
                    if (data.FilterRecordPerFile.TryGetValue(run, out var filterRecord))
                        cleaned.FilterRecordPerFile[run] = filterRecord;
                }
                result.Cleaned = cleaned;
            }
            return result;
        }

        /// <summary>
        /// Every protein of one run with what the plan does to it: kept, or removed and by which rule, with its intensity
        /// against the blank level of the run's scope. The same decision as the cleaned data.
        /// </summary>
        public static List<RunProteinRow> DescribeRun(ProteomicsData data, BackgroundRemovalPlan plan, string run)
        {
            var rows = new List<RunProteinRow>();
            if (data == null || !data.ProteinsPerFile.TryGetValue(run, out var proteins))
                return rows;
            var settings = plan.Settings;
            bool removing = settings.RemovesBackground && plan.SelectedBlanks.Count > 0;
            plan.ScopeByRun.TryGetValue(run, out var scope);
            if (!removing) scope = null;
            bool requireBoth = settings.UseFrequency && settings.UseIntensity && settings.RequireBothRules;
            string k = settings.IntensityFactor.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture);

            foreach (var protein in proteins)
            {
                var decision = Decide(data, scope, settings, run, protein);
                BlankProteinStats? stats = null;
                scope?.BlankProteins.TryGetValue(protein, out stats);
                double? intensity = TryIntensity(data, protein, run, out var v) ? v : null;
                double? level = stats != null && !double.IsNaN(stats.Level) ? stats.Level : null;
                rows.Add(new RunProteinRow
                {
                    Protein = protein,
                    Genes = data.ProteinToGeneMap.TryGetValue(protein, out var g) ? g : "",
                    Removed = decision != Decision.Kept,
                    Status = decision switch
                    {
                        Decision.Frequency when requireBoth => $"Removed: frequent in blanks and below {k}x blank level",
                        Decision.Frequency => "Removed: frequent in blanks",
                        Decision.Intensity => $"Removed: below {k}x blank level",
                        _ => stats != null ? "Kept (also in blanks)" : "Kept"
                    },
                    Intensity = intensity,
                    BlankLevel = level,
                    RunToBlank = intensity.HasValue && level.HasValue && level.Value > 0 ? intensity.Value / level.Value : null,
                    BlankDetections = stats?.Detections ?? 0,
                    SelectedBlanks = scope?.SelectedBlanks.Count ?? 0
                });
            }
            return rows;
        }

        /// <summary>
        /// The negative-control proteins table: every protein found in a selected blank, per scope, with how often the
        /// blanks and the cells of the scope detect it, how strong the cells are against the blank level, and what the
        /// rules do to it.
        /// </summary>
        public static List<BlankProteinRow> DescribeBlankProteins(ProteomicsData data, BackgroundRemovalPlan plan)
        {
            var rows = new List<BlankProteinRow>();
            var settings = plan.Settings;
            foreach (var scope in plan.Scopes)
            {
                var cellRuns = scope.Runs.Where(r => !plan.BlankRuns.Contains(r)).ToList();
                var cellSets = cellRuns.Select(r => data.ProteinsPerFile.TryGetValue(r, out var p)
                    ? new HashSet<string>(p, StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal)).ToList();

                foreach (var (protein, stats) in scope.BlankProteins)
                {
                    var row = new BlankProteinRow
                    {
                        Protein = protein,
                        Genes = data.ProteinToGeneMap.TryGetValue(protein, out var g) ? g : "",
                        Scope = scope.UsesProjectBlanks ? $"{scope.Name} (for {string.Join(", ", plan.PlatesUsingProjectBlanks)})" : scope.Name,
                        BlankDetections = stats.Detections,
                        SelectedBlanks = scope.SelectedBlanks.Count,
                        BlankFraction = stats.Fraction,
                        BlankLevel = stats.Level,
                        CellRuns = cellRuns.Count
                    };
                    var ratios = new List<double>();
                    for (int i = 0; i < cellRuns.Count; i++)
                    {
                        if (!cellSets[i].Contains(protein))
                            continue;
                        row.CellDetections++;
                        if (!double.IsNaN(stats.Level) && stats.Level > 0 && TryIntensity(data, protein, cellRuns[i], out var v))
                            ratios.Add(v / stats.Level);
                        if (!settings.RemovesBackground || Decide(data, scope, settings, cellRuns[i], protein) == Decision.Kept)
                            row.CellKept++;
                    }
                    if (ratios.Count > 0)
                        row.MedianCellToBlank = Median(ratios);
                    bool alwaysRemoved = scope.FrequentProteins.Contains(protein) && !(settings.UseIntensity && settings.RequireBothRules);
                    row.Status = !settings.RemovesBackground ? "Not applied"
                        : alwaysRemoved || (row.CellDetections > 0 && row.CellKept == 0) ? "Removed"
                        : row.CellKept < row.CellDetections ? "Partly removed"
                        : "Kept";
                    rows.Add(row);
                }
            }
            return rows;
        }
    }
}

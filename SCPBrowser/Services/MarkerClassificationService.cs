using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Marker-only cell classification: the user defines classes as a name + a set of marker genes (no expression
    /// profile required). Each cell is scored against each class and assigned its best match. Fully decoupled from
    /// the profile-based <see cref="CellTypePredictor"/>.
    /// </summary>
    public class MarkerClassificationService : DatabaseServiceBase
    {
        public const string Unassigned = "Unassigned";

        /// <summary>The outcome for a cell whose two best classes score almost the same: no class is chosen.</summary>
        public const string Ambiguous = "Ambiguous";

        /// <summary>
        /// A cell is <see cref="Ambiguous"/> when its runner-up class's normalised score is less than this far below the
        /// best one (both on the 0 to 1 scale where 1 means every marker of the panel was found).
        /// </summary>
        public const double AmbiguityMargin = 0.10;

        /// <summary>
        /// scorer_method tag written for marker-based assignments. Distinct from "Standard"/"Quantitative" so the
        /// classification manager cannot serve these rows as profile-classifier output, and so the diagnostics
        /// export can blank the metrics this scorer never computes.
        /// </summary>
        public const string MarkerScorerMethod = "Marker";

        public MarkerClassificationService(string projectDbPath) : base(projectDbPath) { }

        /// <summary>
        /// The negative-control background removal applied to the loaded data, or null: a protein removed from a cell as
        /// background does not count as one of its markers, and blank runs are not classified as cells.
        /// </summary>
        public BackgroundRemovalResult? BackgroundRemoval { get; set; }

        /// <summary>
        /// The project's data as loaded, before background removal: what every other view reads. The cells it holds are
        /// scored on it. What the import stored (protein_quant_summary) stands in only for a run it does not hold, whose
        /// report is missing, and for all of them when no data is loaded: the stored rows of a project imported before the
        /// 1% FDR filter also hold identifications above it, which no other view shows.
        /// </summary>
        public ProteomicsData? LoadedData { get; set; }

        // ------------------------------------------------------------------ CRUD

        public async Task<List<MarkerClass>> GetClassesAsync()
        {
            await new ProjectDatabaseService(_projectDbPath).EnsureMarkerClassesTablesExistAsync();
            var classes = await QueryAsync(
                "SELECT class_name, color, enabled FROM marker_classes ORDER BY class_name",
                r => new MarkerClass { Name = r.GetString(0), Color = r.IsDBNull(1) ? null : r.GetString(1), Enabled = r.GetInt32(2) != 0 });
            var genes = await QueryAsync(
                "SELECT class_name, gene_name, enabled FROM marker_class_genes",
                r => (cls: r.GetString(0), gene: r.GetString(1), enabled: r.GetInt32(2) != 0));
            var byClass = genes.GroupBy(g => g.cls, StringComparer.OrdinalIgnoreCase)
                               .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            foreach (var c in classes)
                if (byClass.TryGetValue(c.Name, out var list))
                {
                    c.Genes = list.Select(x => x.gene).ToList();
                    c.DisabledGenes = new HashSet<string>(list.Where(x => !x.enabled).Select(x => x.gene), StringComparer.OrdinalIgnoreCase);
                }
            return classes;
        }

        /// <summary>
        /// Saves a class: a new one, or the markers of the one with its name. With <paramref name="renamedFrom"/>, the class
        /// of that name takes the new name first, in the same transaction, so it is still one class, with its markers
        /// switched off and on as they were.
        /// </summary>
        public async Task SaveClassAsync(MarkerClass cls, string? renamedFrom = null)
        {
            await new ProjectDatabaseService(_projectDbPath).EnsureMarkerClassesTablesExistAsync();
            await WithConnectionAsync(async conn =>
            {
                using var tx = conn.BeginTransaction();

                if (renamedFrom != null && !string.Equals(renamedFrom, cls.Name, StringComparison.Ordinal))
                {
                    foreach (var table in new[] { "marker_classes", "marker_class_genes" })
                    {
                        using var rename = conn.CreateCommand();
                        rename.Transaction = tx;
                        rename.CommandText = $"UPDATE {table} SET class_name = @new WHERE class_name = @old";
                        rename.Parameters.AddWithValue("@new", cls.Name);
                        rename.Parameters.AddWithValue("@old", renamedFrom);
                        await rename.ExecuteNonQueryAsync();
                    }
                }

                // Preserve which markers were disabled, so editing the gene-list text doesn't silently re-enable them.
                var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var sel = conn.CreateCommand())
                {
                    sel.Transaction = tx;
                    sel.CommandText = "SELECT gene_name FROM marker_class_genes WHERE class_name = @n AND enabled = 0";
                    sel.Parameters.AddWithValue("@n", cls.Name);
                    using var r = await sel.ExecuteReaderAsync();
                    while (await r.ReadAsync()) disabled.Add(r.GetString(0));
                }

                using (var up = conn.CreateCommand())
                {
                    up.Transaction = tx;
                    up.CommandText = "INSERT INTO marker_classes (class_name, color) VALUES (@n, @c) ON CONFLICT(class_name) DO UPDATE SET color = @c";
                    up.Parameters.AddWithValue("@n", cls.Name);
                    up.Parameters.AddWithValue("@c", (object?)cls.Color ?? DBNull.Value);
                    await up.ExecuteNonQueryAsync();
                }
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM marker_class_genes WHERE class_name = @n";
                    del.Parameters.AddWithValue("@n", cls.Name);
                    await del.ExecuteNonQueryAsync();
                }
                using (var ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT OR IGNORE INTO marker_class_genes (class_name, gene_name, enabled) VALUES (@n, @g, @e)";
                    var pn = ins.Parameters.Add("@n", SqliteType.Text);
                    var pg = ins.Parameters.Add("@g", SqliteType.Text);
                    var pe = ins.Parameters.Add("@e", SqliteType.Integer);
                    foreach (var g in cls.Genes.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        pn.Value = cls.Name; pg.Value = g; pe.Value = disabled.Contains(g) ? 0 : 1;
                        await ins.ExecuteNonQueryAsync();
                    }
                }
                await tx.CommitAsync();
            });
        }

        public Task DeleteClassAsync(string className) =>
            WithConnectionAsync(async conn =>
            {
                using var tx = conn.BeginTransaction();
                foreach (var sql in new[]
                {
                    "DELETE FROM marker_class_genes WHERE class_name = @n",
                    "DELETE FROM marker_classes WHERE class_name = @n"
                })
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx; cmd.CommandText = sql;
                    cmd.Parameters.AddWithValue("@n", className);
                    await cmd.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
            });

        public async Task<int> GetMinMarkersAsync()
        {
            var s = await new ProjectDatabaseService(_projectDbPath).GetSettingAsync("marker_min_markers", "2");
            return int.TryParse(s, out var v) && v > 0 ? v : 2;
        }

        public Task SetMinMarkersAsync(int n) =>
            new ProjectDatabaseService(_projectDbPath).SetSettingAsync("marker_min_markers", Math.Max(1, n).ToString());

        /// <summary>Enables/disables a whole class. A disabled class is skipped entirely during classification.</summary>
        public Task SetClassEnabledAsync(string className, bool enabled) =>
            ExecuteNonQueryAsync(
                "UPDATE marker_classes SET enabled = @e WHERE class_name = @c",
                cmd => { cmd.Parameters.AddWithValue("@e", enabled ? 1 : 0); cmd.Parameters.AddWithValue("@c", className); });

        /// <summary>Enables/disables a single marker within a class (per-class). Disabled markers are excluded from scoring but stay visible in diagnostics.</summary>
        public Task SetMarkerEnabledAsync(string className, string gene, bool enabled) =>
            ExecuteNonQueryAsync(
                "UPDATE marker_class_genes SET enabled = @e WHERE class_name = @c AND gene_name = @g",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@e", enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("@c", className);
                    cmd.Parameters.AddWithValue("@g", gene);
                });

        // ------------------------------------------------------------------ scorer (pure)

        /// <summary>
        /// Assigns each cell to its best marker class.
        /// Score(class) = (sum of the specificity weights of the class's markers found in the cell) x (found / panel size).
        /// The specificity weight of a gene is log(1 + #classes / #classes containing it), so markers unique to one
        /// class count far more than shared ones, and the found share makes the score grow faster than the number of
        /// markers hit. Classes are RANKED by the score divided by the most their panel could award (every marker
        /// found), a 0 to 1 value: a complete short panel beats half of a long one, whose raw score is larger only
        /// because the list is longer. A class is eligible only if at least <paramref name="minMarkers"/> of its genes
        /// are found; with none eligible the cell is <see cref="Unassigned"/>. When the runner-up's normalised score is
        /// less than <see cref="AmbiguityMargin"/> below the best, the cell is <see cref="Ambiguous"/>. Ties in the
        /// normalised score are broken by the raw score, then by class name, so the outcome never depends on order.
        /// </summary>
        public static Dictionary<string, MarkerAssignment> Classify(
            IReadOnlyDictionary<string, HashSet<string>> cellGenes,
            IReadOnlyList<MarkerClass> classes,
            int minMarkers)
        {
            // Disabled classes are skipped entirely; disabled markers are excluded from the panel and the shared-by
            // count, so disabling either fully removes its influence.
            var enabledClasses = classes.Where(c => c.Enabled).ToList();
            int classCount = Math.Max(1, enabledClasses.Count);
            var panels = enabledClasses
                .Select(c => (Cls: c, Panel: c.EnabledGenes.Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
                .ToList();

            var sharedBy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, panel) in panels)
                foreach (var g in panel)
                    sharedBy[g] = sharedBy.GetValueOrDefault(g) + 1;
            double Weight(string g) => Math.Log(1.0 + (double)classCount / Math.Max(1, sharedBy.GetValueOrDefault(g, 1)));

            int floor = Math.Max(1, minMarkers);
            var result = new Dictionary<string, MarkerAssignment>(cellGenes.Count);
            foreach (var (cell, genes) in cellGenes)
            {
                var candidates = new List<(MarkerClass cls, double normalised, double score, int k)>();
                foreach (var (cls, panel) in panels)
                {
                    if (panel.Count == 0) continue;
                    var detected = panel.Where(genes.Contains).ToList();
                    int k = detected.Count;
                    if (k < floor) continue;
                    double score = detected.Sum(Weight) * ((double)k / panel.Count);
                    // The score against the most this panel could award (every marker found): bounded to [0,1], so
                    // panels of different lengths compare fairly, and comparable with the 0-1 threshold slider.
                    double maxAttainable = panel.Sum(Weight);
                    double normalised = maxAttainable > 0 ? Math.Min(1.0, score / maxAttainable) : 0.0;
                    candidates.Add((cls, normalised, score, k));
                }

                var ranked = candidates
                    .OrderByDescending(c => c.normalised)
                    .ThenByDescending(c => c.score)
                    .ThenBy(c => c.cls.Name, StringComparer.Ordinal)
                    .ToList();
                if (ranked.Count == 0)
                {
                    result[cell] = new MarkerAssignment { ClassName = Unassigned };
                    continue;
                }

                var best = ranked[0];
                var runnerUp = ranked.Count > 1 ? ranked[1] : default;
                bool ambiguous = ranked.Count > 1 && best.normalised - runnerUp.normalised < AmbiguityMargin;
                result[cell] = new MarkerAssignment
                {
                    ClassName = ambiguous ? Ambiguous : best.cls.Name,
                    Score = best.score,
                    Confidence = best.normalised,
                    MarkersFound = best.k,
                    RunnerUp = ranked.Count > 1 ? runnerUp.cls.Name : null,
                    RunnerUpConfidence = ranked.Count > 1 ? runnerUp.normalised : 0.0
                };
            }
            return result;
        }

        // ------------------------------------------------------------------ DB-driven classify + store

        /// <summary>
        /// Builds each cell's detected genes from the data as loaded + protein_annotations, runs the scorer, and
        /// stores the assignments via the existing classification table so the scatter can colour by them. Returns a
        /// class → cell-count summary.
        /// </summary>
        public async Task<Dictionary<string, int>> ClassifyAndStoreAsync(IProgress<string>? progress = null)
        {
            progress?.Report("Loading marker classes...");
            var classes = await GetClassesAsync();
            if (classes.Count == 0) return new Dictionary<string, int>();
            int minMarkers = await GetMinMarkersAsync();

            var levels = await BuildCellGeneLevelsAsync(progress);
            int topPercent = await GetExprTopPctAsync(), gatePercent = await GetExprGatePctAsync();
            string parameters = ClassificationParameters.ForMarkerPanels(classes, minMarkers, topPercent, gatePercent);
            var cellGenes = HighExpressionGenes(levels, topPercent / 100.0, gatePercent / 100.0);

            progress?.Report($"Classifying {cellGenes.Count} cells...");
            var assignments = Classify(cellGenes, classes, minMarkers);

            var predictions = new Dictionary<string, CellTypePredictionResult>();
            foreach (var kv in assignments)
            {
                // HypergeometricPValue is left at its default 0.0 by this scorer, which reads as "infinitely
                // significant" downstream. Set it to 1.0 (no evidence) so an unmeasured quantity cannot be
                // mistaken for a measured one; the diagnostics export blanks it for this method regardless.
                var score = new CellTypeScore
                {
                    CompositeScore = kv.Value.Score,
                    HypergeometricPValue = 1.0
                };
                predictions[kv.Key] = new CellTypePredictionResult
                {
                    TopCellType = kv.Value.ClassName,
                    TopScore = score,
                    // Bounded [0,1] - see MarkerAssignment.Confidence. The raw score stays in CompositeScore.
                    Confidence = kv.Value.Confidence,
                    ScorerMethod = MarkerScorerMethod,
                    Scores = new Dictionary<string, CellTypeScore> { { kv.Value.ClassName, score } },
                    // What the call was made from: the cell's levels and the panels with their settings.
                    InputFingerprint = levels.TryGetValue(kv.Key, out var cellLevels) ? InputFingerprint(kv.Key, cellLevels, parameters) : null,
                };
            }

            int? importId = await new ParquetDataService(_projectDbPath).GetMostRecentImportIdAsync();
            if (importId.HasValue && predictions.Count > 0)
            {
                var svc = new CellTypeClassificationService(_projectDbPath);
                // Replace every stored row in one transaction, as the profile-classifier path does. Without the
                // deletion, a marker run covering a different raw-file set than a previous run leaves the other method's
                // rows behind (raw_file_id is UNIQUE, so INSERT OR REPLACE only overwrites the overlap) and the table ends
                // up mixing methods; in one transaction, a failed save leaves the previous labels as they were.
                // Tag explicitly. The parameter defaults to "Standard", which made these rows indistinguishable
                // from CellTypePredictor output - so on the next project open the manager adopted "Standard",
                // served the marker rows as profile-classifier results, and exported fabricated metric columns.
                await svc.ReplaceCellTypeClassificationsAsync(predictions, MarkerScorerMethod, parameters);
            }

            progress?.Report("Done.");
            return assignments.Values.GroupBy(a => a.ClassName).ToDictionary(g => g.Key, g => g.Count());
        }

        /// <summary>
        /// The fingerprint of a marker call: the cell's levels (after contaminants, excluded runs and background removal)
        /// and the panels with their settings (<see cref="ClassificationParameters.ForMarkerPanels"/>).
        /// </summary>
        private static string InputFingerprint(string cell, IReadOnlyDictionary<string, double> levels, string parameters) =>
            ClassificationInputs.RunFingerprint(cell, levels, parameters, "marker panels");

        /// <summary>
        /// Whether the stored marker labels were made from the panels' current input: the same cells, each with the
        /// levels and the panels and settings it was classified with. A class enabled or disabled, a marker or a setting
        /// changed, or the data changed, gives false. Labels stored before marker calls carried a fingerprint, all of
        /// them, are taken as before; a mix of the two is not. True when no marker label is stored.
        /// </summary>
        public async Task<bool> StoredLabelsMatchCurrentInputAsync()
        {
            var stored = (await new CellTypeClassificationService(_projectDbPath).LoadCellTypeClassificationsAsync())
                .Where(kv => string.Equals(ProjectClassificationMethod.StoredRowMethod(kv.Value.ScorerMethod), MarkerScorerMethod,
                    StringComparison.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key, kv => kv.Value.InputFingerprint, StringComparer.Ordinal);
            if (stored.Count == 0) return true;
            int fingerprinted = stored.Values.Count(f => f != null);
            if (fingerprinted == 0) return true;
            if (fingerprinted != stored.Count) return false;

            var classes = await GetClassesAsync();
            if (classes.Count == 0) return false;
            int minMarkers = await GetMinMarkersAsync();
            var levels = await BuildCellGeneLevelsAsync(null);
            int topPercent = await GetExprTopPctAsync(), gatePercent = await GetExprGatePctAsync();
            string parameters = ClassificationParameters.ForMarkerPanels(classes, minMarkers, topPercent, gatePercent);
            return levels.Count == stored.Count
                && levels.All(kv => stored.TryGetValue(kv.Key, out var fingerprint)
                                    && string.Equals(fingerprint, InputFingerprint(kv.Key, kv.Value, parameters), StringComparison.Ordinal));
        }

        /// <summary>
        /// Builds each cell's gene → highest intensity map from the data as loaded (<see cref="LoadedData"/>; a run it does
        /// not hold, from protein_quant_summary) + protein_annotations.
        /// </summary>
        private async Task<Dictionary<string, Dictionary<string, double>>> BuildCellGeneLevelsAsync(IProgress<string>? progress)
        {
            progress?.Report("Loading protein annotations...");
            var protGene = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await WithConnectionAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT accession, gene_name FROM protein_annotations WHERE gene_name IS NOT NULL AND gene_name <> ''";
                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) protGene[r.GetString(0)] = r.GetString(1);
            });

            // Honor user-flagged contaminants (the same protein_contaminants table the PCA/UMAP/profile analyses and
            // the PLP export use) so a flagged protein group is excluded from marker classification too.
            var pdb = new ProjectDatabaseService(_projectDbPath);
            await pdb.EnsureExcludedRunsTableExistsAsync();   // an excluded run is not scored (read in the query below)
            // The same list the profile classifier leaves out (one reader for both).
            var contaminants = await new CellTypeClassificationService(_projectDbPath).GetAppliedContaminantsAsync();

            progress?.Report("Reading protein intensities per cell...");
            var removal = BackgroundRemoval;
            var levels = new Dictionary<string, Dictionary<string, double>>(RunIdentity.Comparer);
            void Add(string cell, string group, double v)
            {
                if (contaminants.Count > 0 && contaminants.Contains(group)) return; // excluded: user-flagged contaminant
                if (removal != null && !removal.Keeps(cell, group)) return; // negative-control background, or a blank
                if (!levels.TryGetValue(cell, out var gl)) { gl = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase); levels[cell] = gl; }
                foreach (var g in GenesForGroup(group, protGene))
                    if (!gl.TryGetValue(g, out var cur) || v > cur) gl[g] = v;
            }

            // The project's runs, but the excluded ones: those the loaded data holds are read from it.
            var loaded = LoadedData;
            var inData = new HashSet<string>(loaded?.RawFileNames ?? new List<string>(), RunIdentity.Comparer);
            var runs = await QueryAsync(
                "SELECT raw_file_id, raw_file_name FROM raw_files WHERE raw_file_id NOT IN (SELECT raw_file_id FROM excluded_runs)",
                r => (Id: r.GetInt32(0), Name: r.GetString(1)));
            var scored = runs.Where(run => inData.Contains(run.Name)).Select(run => run.Name).ToHashSet(RunIdentity.Comparer);
            var stored = runs.Where(run => !inData.Contains(run.Name)).ToDictionary(run => run.Id, run => run.Name);
            if (scored.Count > 0)
                foreach (var (group, perRun) in loaded!.ProteinQuantMatrix)
                    foreach (var (cell, value) in perRun)
                        if (value > 0 && scored.Contains(cell))
                            Add(cell, group, value);
            if (stored.Count > 0)
                await WithConnectionAsync(async conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT raw_file_id, protein_id, median_intensity FROM protein_quant_summary WHERE median_intensity IS NOT NULL";
                    using var r = await cmd.ExecuteReaderAsync();
                    while (await r.ReadAsync())
                        if (stored.TryGetValue(r.GetInt32(0), out string? cell))
                            Add(cell, r.GetString(1), r.GetDouble(2));
                });
            return levels;
        }

        /// <summary>
        /// Per cell, the set of genes the cell expresses HIGH. Only markers detected in MORE than
        /// <paramref name="gatePrevalence"/> of cells (broadly-detected / "abundant") get the intensity cut — a cell
        /// must be in their top <paramref name="topFraction"/> of expressers to count them. Sparse / specific markers
        /// (detection ≤ gate) are trusted on detection alone, so a genuine low-abundance marker is never half-discarded
        /// by ranking. This is the expression-aware replacement for plain detection that tames ubiquitous proteins
        /// (e.g. C3) without harming low-abundance specific markers.
        /// </summary>
        public static Dictionary<string, HashSet<string>> HighExpressionGenes(
            Dictionary<string, Dictionary<string, double>> levels, double topFraction, double gatePrevalence)
        {
            topFraction = Math.Clamp(topFraction, 0.01, 1.0);
            int total = Math.Max(1, levels.Count);

            // Each cell's intensities are taken relative to the cell's own median intensity, so "high" means high for
            // that cell: a deeper or larger cell, whose every protein reads higher, no longer passes every cut.
            levels = RelativeToCellMedian(levels);

            var byGene = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
            foreach (var gl in levels.Values)
                foreach (var kv in gl)
                {
                    if (!byGene.TryGetValue(kv.Key, out var list)) { list = new List<double>(); byGene[kv.Key] = list; }
                    list.Add(kv.Value);
                }
            var thr = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in byGene)
            {
                if ((double)kv.Value.Count / total <= gatePrevalence)
                {
                    thr[kv.Key] = double.NegativeInfinity; // sparse / specific marker → trust detection, no rank-cut
                    continue;
                }
                thr[kv.Key] = TopFractionCut(kv.Value, topFraction);
            }
            var result = new Dictionary<string, HashSet<string>>(levels.Count, RunIdentity.Comparer);
            foreach (var (cell, gl) in levels)
            {
                var hi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in gl)
                    if (kv.Value >= thr[kv.Key]) hi.Add(kv.Key);
                result[cell] = hi;
            }
            return result;
        }

        /// <summary>
        /// The intensity a cell needs to be in the top <paramref name="topFraction"/> of <paramref name="values"/> (the
        /// cells expressing a marker): the number of cells kept is that fraction of them rounded up, at least one, and
        /// every cell tied with the last one kept is kept too, so the cut never splits equal values. With four distinct
        /// values and 50%, two cells are kept; with two, one. The list is sorted in place.
        /// </summary>
        public static double TopFractionCut(List<double> values, double topFraction)
        {
            if (values.Count == 0) return double.PositiveInfinity;
            values.Sort();
            // A small allowance, so that a fraction meant exactly (0.5 of 4) is not rounded up by floating-point error.
            int keep = Math.Clamp((int)Math.Ceiling(topFraction * values.Count - 1e-9), 1, values.Count);
            return values[values.Count - keep];
        }

        /// <summary>
        /// Each cell's intensities divided by the cell's median intensity (a cell with a median of zero or less keeps its
        /// values). The input is not changed.
        /// </summary>
        private static Dictionary<string, Dictionary<string, double>> RelativeToCellMedian(
            Dictionary<string, Dictionary<string, double>> levels)
        {
            var relative = new Dictionary<string, Dictionary<string, double>>(levels.Count, RunIdentity.Comparer);
            foreach (var (cell, gl) in levels)
            {
                var sorted = gl.Values.OrderBy(v => v).ToList();
                double median = sorted.Count == 0 ? 0
                    : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2]
                    : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2.0;
                double scale = median > 0 ? median : 1.0;
                var rel = new Dictionary<string, double>(gl.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in gl) rel[kv.Key] = kv.Value / scale;
                relative[cell] = rel;
            }
            return relative;
        }

        /// <summary>Expression cutoff: a cell counts as "high" for a marker if it's in this top % of expressers. Default 50.</summary>
        public async Task<int> GetExprTopPctAsync()
        {
            var s = await new ProjectDatabaseService(_projectDbPath).GetSettingAsync("marker_expr_top_pct", "50");
            return int.TryParse(s, out var v) && v >= 1 && v <= 100 ? v : 50;
        }

        public Task SetExprTopPctAsync(int pct) =>
            new ProjectDatabaseService(_projectDbPath).SetSettingAsync("marker_expr_top_pct", Math.Clamp(pct, 1, 100).ToString());

        /// <summary>Prevalence gate: only markers detected in MORE than this % of cells get the intensity cut; sparser markers are trusted on detection. Default 50.</summary>
        public async Task<int> GetExprGatePctAsync()
        {
            var s = await new ProjectDatabaseService(_projectDbPath).GetSettingAsync("marker_expr_gate_pct", "50");
            return int.TryParse(s, out var v) && v >= 0 && v <= 100 ? v : 50;
        }

        public Task SetExprGatePctAsync(int pct) =>
            new ProjectDatabaseService(_projectDbPath).SetSettingAsync("marker_expr_gate_pct", Math.Clamp(pct, 0, 100).ToString());

        /// <summary>
        /// Computes diagnostics for the current classes + markers: per-class cell counts and, per marker, its
        /// prevalence across all cells, specificity weight, and how much it contributed to its class's assignments —
        /// so the user can see which marker is "taking over" and disable it. Does NOT save assignments.
        /// </summary>
        public async Task<MarkerClassDiagnostics> ComputeDiagnosticsAsync(IProgress<string>? progress = null)
        {
            var classes = await GetClassesAsync();
            var diag = new MarkerClassDiagnostics();
            if (classes.Count == 0) return diag;
            int minMarkers = await GetMinMarkersAsync();

            var levels = await BuildCellGeneLevelsAsync(progress);
            int total = levels.Count;
            diag.TotalCells = total;
            if (total == 0) return diag;

            var cellGenes = HighExpressionGenes(levels, await GetExprTopPctAsync() / 100.0, await GetExprGatePctAsync() / 100.0);
            progress?.Report("Classifying for diagnostics...");
            var assignments = Classify(cellGenes, classes, minMarkers);

            var counts = assignments.Values.GroupBy(a => a.ClassName).ToDictionary(g => g.Key, g => g.Count());
            diag.ClassCounts = counts.OrderByDescending(kv => kv.Value)
                .Select(kv => new ClassCount { ClassName = kv.Key, CellCount = kv.Value, Fraction = (double)kv.Value / total })
                .ToList();

            // Specificity weights over the enabled panels (same formula the scorer uses).
            int classCount = Math.Max(1, classes.Count(c => c.Enabled));
            var sharedBy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in classes.Where(c => c.Enabled))
                foreach (var g in c.EnabledGenes.Distinct(StringComparer.OrdinalIgnoreCase))
                    sharedBy[g] = sharedBy.GetValueOrDefault(g) + 1;
            double Weight(string g) => Math.Log(1.0 + (double)classCount / Math.Max(1, sharedBy.GetValueOrDefault(g, 1)));

            // Detection (any intensity) from the levels; high-expression (what now drives scoring) + per-(assigned-class, gene) hits from cellGenes.
            var geneDet = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var gl in levels.Values)
                foreach (var g in gl.Keys)
                    geneDet[g] = geneDet.GetValueOrDefault(g) + 1;

            var geneHigh = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var assignedHit = new Dictionary<(string cls, string gene), int>();
            foreach (var (cell, genes) in cellGenes)
            {
                string asg = assignments[cell].ClassName;
                foreach (var g in genes)
                {
                    geneHigh[g] = geneHigh.GetValueOrDefault(g) + 1;
                    var key = (asg, g);
                    assignedHit[key] = assignedHit.GetValueOrDefault(key) + 1;
                }
            }

            foreach (var c in classes)
            {
                int classN = counts.GetValueOrDefault(c.Name, 0);
                foreach (var gene in c.Genes.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    bool enabled = !c.DisabledGenes.Contains(gene);
                    int det = geneDet.GetValueOrDefault(gene, 0);
                    int high = geneHigh.GetValueOrDefault(gene, 0);
                    // A marker switched off took no part in the scoring, so no cell is credited to it.
                    int hits = enabled ? assignedHit.GetValueOrDefault((c.Name, gene), 0) : 0;
                    diag.Markers.Add(new MarkerStat
                    {
                        ClassName = c.Name,
                        Gene = gene,
                        Enabled = enabled,
                        DetectionCount = det,
                        DetectionFraction = (double)det / total,
                        HighCount = high,
                        HighFraction = (double)high / total,
                        Weight = enabled ? Weight(gene) : 0,
                        AssignedHits = hits,
                        AssignedFraction = (double)hits / total,
                        ContributionFraction = classN > 0 ? (double)hits / classN : 0
                    });
                }
            }
            diag.Markers = diag.Markers.OrderByDescending(m => m.DetectionFraction)
                                       .ThenBy(m => m.ClassName, StringComparer.OrdinalIgnoreCase).ToList();
            progress?.Report("Done.");
            return diag;
        }

        /// <summary>Maps a protein group ("P1;P2" or "RPL4_HUMAN") to gene symbols via annotations, falling back to id parsing.</summary>
        private static IEnumerable<string> GenesForGroup(string proteinGroup, Dictionary<string, string> protGene)
        {
            foreach (var part in proteinGroup.Split(';', ','))
            {
                var p = part.Trim();
                if (p.Length == 0) continue;
                if (protGene.TryGetValue(p, out var g)) yield return g;
                else foreach (var gg in GeneNameUtility.ExtractGeneNamesFromGroup(p)) yield return gg;
            }
        }
    }
}

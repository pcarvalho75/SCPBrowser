using PatternTools;
using PatternTools.PLP;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Label mode for PLP export — determines how runs are classified.
    /// </summary>
    public enum PLPLabelMode
    {
        BioCondition,
        CellType,
        Plate,
        KMeans
    }

    /// <summary>
    /// Export configuration for PLP generation.
    /// </summary>
    public class PLPExportOptions
    {
        public PLPLabelMode PrimaryLabelMode { get; set; } = PLPLabelMode.BioCondition;
        public PLPLabelMode SecondaryLabelMode { get; set; } = PLPLabelMode.CellType;
        public string Description { get; set; } = "SCPBrowser Export";

        /// <summary>
        /// The project's search engine, in the words an export's header uses ("Orion 1.0.0.7", "DIA-NN",
        /// "Orion 1.0.0.7 and 1.0.0.9"). Empty when the export has no project. Written into the file's notes.
        /// </summary>
        public string SearchEngine { get; set; } = "";

        /// <summary>
        /// Maps cell type names to a target name for merging (e.g., "GABAergic neurons" → "Neurons").
        /// Only entries where key != value are actual merges. Can be null if no merges.
        /// </summary>
        public Dictionary<string, string> CellTypeMergeMap { get; set; }
    }

    /// <summary>
    /// One PLP class: the pair of labels its runs carry. Two runs share a class only when both labels are equal,
    /// so (A_B, C) and (A, B_C) stay two classes although their labels joined both read A_B_C.
    /// </summary>
    public readonly record struct PLPClassKey(string Primary, string Secondary);

    /// <summary>
    /// Summary information about the PLP export before saving.
    /// </summary>
    public class PLPExportSummary
    {
        public int TotalRuns { get; set; }
        public int TotalProteins { get; set; }
        /// <summary>Runs per class, keyed by the class name written to the PLP file.</summary>
        public Dictionary<string, int> ClassBreakdown { get; set; } = new();
        /// <summary>The label pair each class name in <see cref="ClassBreakdown"/> stands for.</summary>
        public Dictionary<string, PLPClassKey> ClassLabels { get; set; } = new();
        /// <summary>Why the classes cannot be given names apart; the export is refused while this is set.</summary>
        public string ClassNameConflict { get; set; }
        public int SkippedRuns { get; set; }
        public string SkipReason { get; set; }
    }

    /// <summary>
    /// Service for exporting SCPBrowser data to PatternLab for Proteomics (PLP) format.
    /// Builds a PatternLabProject from selected runs, quantitative protein data,
    /// and classification labels (biological condition, cell type, or plate).
    /// </summary>
    public class PLPExportService
    {
        /// <summary>
        /// Resolves the label string for a given run based on the label mode.
        /// Returns null if the run has no label in that mode.
        /// </summary>
        private static string GetRunLabel(
            string runName,
            PLPLabelMode mode,
            ProteomicsData data,
            Dictionary<string, CellTypePredictionResult> cellTypePredictions,
            Dictionary<string, int> rawFileToPlateId,
            Dictionary<int, string> plateIdToName,
            Dictionary<string, string> cellTypeMergeMap = null,
            Dictionary<string, string> kmeansLabels = null)
        {
            switch (mode)
            {
                case PLPLabelMode.BioCondition:
                    if (data.BiologicalConditionPerFile != null &&
                        data.BiologicalConditionPerFile.TryGetValue(runName, out var condition) &&
                        !string.IsNullOrEmpty(condition))
                        return condition;
                    return null;

                case PLPLabelMode.CellType:
                    if (cellTypePredictions != null &&
                        cellTypePredictions.TryGetValue(runName, out var prediction) &&
                        !string.IsNullOrEmpty(prediction.TopCellType))
                    {
                        var cellType = prediction.TopCellType;
                        if (cellTypeMergeMap != null && cellTypeMergeMap.TryGetValue(cellType, out var merged))
                            cellType = merged;
                        return cellType;
                    }
                    return null;

                case PLPLabelMode.Plate:
                    if (rawFileToPlateId != null &&
                        rawFileToPlateId.TryGetValue(runName, out var plateId) &&
                        plateIdToName != null &&
                        plateIdToName.TryGetValue(plateId, out var plateName) &&
                        !string.IsNullOrEmpty(plateName))
                        return plateName;
                    return null;

                case PLPLabelMode.KMeans:
                    if (kmeansLabels != null &&
                        kmeansLabels.TryGetValue(runName, out var cluster) &&
                        !string.IsNullOrEmpty(cluster))
                        return cluster;
                    return null;

                default:
                    return null;
            }
        }

        /// <summary>
        /// The protein groups a file of <paramref name="exportedRuns"/> holds: those with a value above zero in one of them,
        /// which are the values written. The preview counts these and the file lists them.
        /// </summary>
        private static IEnumerable<string> ExportedProteins(ProteomicsData data, IReadOnlyCollection<string> exportedRuns) =>
            data.ProteinQuantMatrix.Where(row => exportedRuns.Any(run => row.Value.TryGetValue(run, out double value) && value > 0)).Select(row => row.Key);

        /// <summary>The name of the first protein of a group ("P1;P2") the search database describes; empty when it describes none.</summary>
        private static string DescriptionOf(string proteinGroup, Dictionary<string, FastaParserService.ProteinAnnotation> annotations)
        {
            if (annotations == null)
                return "";
            foreach (string accession in proteinGroup.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Prepend(proteinGroup))
                if (annotations.TryGetValue(accession, out var annotation) && !string.IsNullOrEmpty(annotation.ProteinName))
                    return annotation.ProteinName;
            return "";
        }

        /// <summary>
        /// Generates a preview summary of what the export will contain.
        /// </summary>
        public static PLPExportSummary GetExportSummary(
            List<string> selectedRuns,
            ProteomicsData data,
            PLPExportOptions options,
            Dictionary<string, CellTypePredictionResult> cellTypePredictions,
            Dictionary<string, int> rawFileToPlateId,
            Dictionary<int, string> plateIdToName,
            Dictionary<string, string> kmeansLabels = null)
        {
            var summary = new PLPExportSummary();
            var exportedRuns = new List<string>();
            var runsPerClass = new Dictionary<PLPClassKey, int>();
            int skipped = 0;
            int missingPrimary = 0;
            int missingSecondary = 0;

            foreach (var run in selectedRuns)
            {
                string primary = GetRunLabel(run, options.PrimaryLabelMode, data, cellTypePredictions, rawFileToPlateId, plateIdToName, options.CellTypeMergeMap, kmeansLabels);
                string secondary = GetRunLabel(run, options.SecondaryLabelMode, data, cellTypePredictions, rawFileToPlateId, plateIdToName, options.CellTypeMergeMap, kmeansLabels);

                if (primary == null || secondary == null)
                {
                    // Track which side is missing so the UI can name the dropdown that has to change.
                    if (primary == null) missingPrimary++;
                    if (secondary == null) missingSecondary++;
                    skipped++;
                    continue;
                }

                exportedRuns.Add(run);
                var key = new PLPClassKey(primary, secondary);
                runsPerClass[key] = runsPerClass.TryGetValue(key, out int count) ? count + 1 : 1;
            }

            var classBreakdown = new Dictionary<string, int>();
            var classLabels = new Dictionary<string, PLPClassKey>();
            var classNames = NameClasses(runsPerClass.Keys, out string conflict);
            if (classNames != null)
            {
                foreach (var kvp in runsPerClass)
                {
                    classBreakdown[classNames[kvp.Key]] = kvp.Value;
                    classLabels[classNames[kvp.Key]] = kvp.Key;
                }
            }

            summary.TotalRuns = selectedRuns.Count - skipped;
            summary.TotalProteins = data.ProteinQuantMatrix == null ? 0 : ExportedProteins(data, exportedRuns).Count();
            summary.ClassBreakdown = classBreakdown;
            summary.ClassLabels = classLabels;
            summary.ClassNameConflict = conflict;
            summary.SkippedRuns = skipped;
            summary.SkipReason = skipped > 0 ? BuildSkipReason(options, missingPrimary, missingSecondary) : null;

            return summary;
        }

        /// <summary>
        /// Names the label mode that actually blocked the runs and what to do about it. The old
        /// "No label available for the selected mode" left the user with a zero-run export and nothing
        /// pointing at the dropdown responsible for it.
        /// </summary>
        private static string BuildSkipReason(PLPExportOptions options, int missingPrimary, int missingSecondary)
        {
            var parts = new List<string>();

            if (missingPrimary > 0)
                parts.Add($"{missingPrimary} have no {DescribeLabelMode(options.PrimaryLabelMode)} label — change Primary Label, or {RemedyForLabelMode(options.PrimaryLabelMode)}");

            if (missingSecondary > 0)
                parts.Add($"{missingSecondary} have no {DescribeLabelMode(options.SecondaryLabelMode)} label — change Secondary Label, or {RemedyForLabelMode(options.SecondaryLabelMode)}");

            return parts.Count > 0
                ? string.Join("; ", parts)
                : "No label available for the selected mode";
        }

        /// <summary>Human-readable name of a label mode, matching the dropdown wording.</summary>
        public static string DescribeLabelMode(PLPLabelMode mode)
        {
            return mode switch
            {
                PLPLabelMode.CellType => "Cell Type",
                PLPLabelMode.Plate => "Plate",
                PLPLabelMode.KMeans => "K-means cluster",
                _ => "Biological Condition",
            };
        }

        private static string RemedyForLabelMode(PLPLabelMode mode)
        {
            return mode switch
            {
                PLPLabelMode.CellType => "classify cells first",
                PLPLabelMode.Plate => "assign the runs to a plate first",
                PLPLabelMode.KMeans => "run k-means first",
                _ => "set biological conditions first",
            };
        }

        /// <summary>
        /// Separators tried, in order, between the two labels of a class name. "_" gives the names exports have
        /// always had; " / " is used only when "_" would give two classes one name.
        /// </summary>
        private static readonly string[] ClassNameSeparators = { "_", " / " };

        /// <summary>
        /// Characters a class name in a PLP file cannot hold: the file keeps one tab-separated line per class, and
        /// PatternLab's reader fails on a "|" anywhere in a name.
        /// </summary>
        private static readonly char[] UnstorableInClassName = { '\t', '\r', '\n', '|' };

        /// <summary>
        /// Names each class for the PLP file. Every class of one export joins its labels with the same separator, the
        /// first that gives every class its own name, so each name stands for one label pair. Returns null and sets
        /// <paramref name="conflict"/> when no separator keeps the names apart, or when a label holds a character a
        /// PLP class name cannot hold.
        /// </summary>
        public static Dictionary<PLPClassKey, string> NameClasses(IEnumerable<PLPClassKey> classes, out string conflict)
        {
            var distinct = classes.Distinct().ToList();

            var unstorable = distinct
                .SelectMany(c => new[] { c.Primary, c.Secondary })
                .FirstOrDefault(label => label.IndexOfAny(UnstorableInClassName) >= 0);
            if (unstorable != null)
            {
                conflict = $"The label \"{unstorable.Replace("\t", " ").Replace("\r", " ").Replace("\n", " ")}\" holds a tab, a line break " +
                           "or a \"|\", which a PLP class name cannot hold. Rename it to export.";
                return null;
            }

            List<PLPClassKey> shared = null;
            string sharedName = null;
            foreach (var separator in ClassNameSeparators)
            {
                var names = distinct.ToDictionary(c => c, c => c.Primary + separator + c.Secondary);
                var clash = names.GroupBy(kvp => kvp.Value, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
                if (clash == null)
                {
                    conflict = null;
                    return names;
                }
                if (shared == null)
                {
                    shared = clash.Select(kvp => kvp.Key).ToList();
                    sharedName = clash.Key;
                }
            }

            conflict = $"The label pairs {string.Join(" and ", shared.Select(c => $"({c.Primary}, {c.Secondary})"))} " +
                       $"would share the class name \"{sharedName}\". Rename one of the labels to export them apart.";
            return null;
        }

        /// <summary>
        /// Resolves the primary/secondary label pair for every selected run. Exposed so the analysis report
        /// can record which run carried which class — with the lasso selection unpersisted, that list is the
        /// only durable record of what actually went into an export.
        /// </summary>
        public static List<(string Run, string Primary, string Secondary)> GetRunLabelPairs(
            List<string> selectedRuns,
            ProteomicsData data,
            PLPExportOptions options,
            Dictionary<string, CellTypePredictionResult> cellTypePredictions,
            Dictionary<string, int> rawFileToPlateId,
            Dictionary<int, string> plateIdToName,
            Dictionary<string, string> kmeansLabels = null)
        {
            var pairs = new List<(string Run, string Primary, string Secondary)>();
            if (selectedRuns == null)
                return pairs;

            foreach (var run in selectedRuns)
            {
                pairs.Add((
                    run,
                    GetRunLabel(run, options.PrimaryLabelMode, data, cellTypePredictions, rawFileToPlateId, plateIdToName, options.CellTypeMergeMap, kmeansLabels),
                    GetRunLabel(run, options.SecondaryLabelMode, data, cellTypePredictions, rawFileToPlateId, plateIdToName, options.CellTypeMergeMap, kmeansLabels)));
            }

            return pairs;
        }

        /// <summary>
        /// The notes PatternLab's reader returns for an export: the description, search engine, quantity label
        /// and protein-filter Methods when available. PatternLab keeps the first line, drops "|" and truncates at "::".
        /// </summary>
        public static string FileNotes(string description, string searchEngine, ProteomicsData data, string proteinFilterMethods = "")
        {
            string notes = string.IsNullOrWhiteSpace(description) ? "SCPBrowser Export" : description;
            string caption = ProteinValues.Caption(data);
            string methods = string.IsNullOrWhiteSpace(proteinFilterMethods) ? "" : SafeNotePart(proteinFilterMethods);
            if (string.IsNullOrWhiteSpace(searchEngine) && caption.Length == 0 && methods.Length == 0)
                return notes;
            notes = SafeNotePart(notes);
            if (notes.Length == 0)
                notes = "SCPBrowser Export";
            string engine = string.IsNullOrWhiteSpace(searchEngine) ? "" : SafeNotePart(searchEngine);
            string values = caption.Length == 0 ? "" : SafeNotePart(caption);
            if (engine.Length > 0)
                notes += " \u00b7 Search engine: " + engine;
            if (values.Length > 0)
                notes += " \u00b7 " + values;
            if (methods.Length > 0)
                notes += " \u00b7 " + methods;
            return notes;
        }

        /// <summary>
        /// Keeps one note part safe for PatternLab's reader: removes line breaks and "|" (which the reader strips, so
        /// ":|:" would collapse into "::") and breaks "::" (at which the reader drops the rest of the description).
        /// </summary>
        private static string SafeNotePart(string text)
        {
            string s = text.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Replace("|", " ");
            while (s.Contains("::", StringComparison.Ordinal))
                s = s.Replace("::", ": :", StringComparison.Ordinal);
            return s.Trim();
        }

        /// <summary>
        /// Builds and saves a PatternLabProject from the given data and options.
        /// </summary>
        public static PatternLabProject Export(
            List<string> selectedRuns,
            ProteomicsData data,
            PLPExportOptions options,
            Dictionary<string, CellTypePredictionResult> cellTypePredictions,
            Dictionary<string, int> rawFileToPlateId,
            Dictionary<int, string> plateIdToName,
            Dictionary<string, FastaParserService.ProteinAnnotation> fastaAnnotations,
            string outputPath,
            Dictionary<string, string> kmeansLabels = null)
        {
            var plp = Build(selectedRuns, data, options, cellTypePredictions, rawFileToPlateId, plateIdToName, fastaAnnotations, kmeansLabels);
            plp.Save(outputPath);
            return plp;
        }

        /// <summary>
        /// Builds a PatternLabProject without saving to disk.
        /// </summary>
        public static PatternLabProject Build(
            List<string> selectedRuns,
            ProteomicsData data,
            PLPExportOptions options,
            Dictionary<string, CellTypePredictionResult> cellTypePredictions,
            Dictionary<string, int> rawFileToPlateId,
            Dictionary<int, string> plateIdToName,
            Dictionary<string, FastaParserService.ProteinAnnotation> fastaAnnotations,
            Dictionary<string, string> kmeansLabels = null)
        {
            if (data?.ProteinQuantMatrix == null || selectedRuns == null || selectedRuns.Count == 0)
                throw new ArgumentException("No data or selected runs to export.");

            // --- Step 1: Build label mappings ---
            // A class is the pair of labels, never their joined text: joining (A_B, C) and (A, B_C) gives one text.
            var runLabels = new Dictionary<string, PLPClassKey>();
            foreach (var run in selectedRuns)
            {
                string primary = GetRunLabel(run, options.PrimaryLabelMode, data, cellTypePredictions, rawFileToPlateId, plateIdToName, options.CellTypeMergeMap, kmeansLabels);
                string secondary = GetRunLabel(run, options.SecondaryLabelMode, data, cellTypePredictions, rawFileToPlateId, plateIdToName, options.CellTypeMergeMap, kmeansLabels);

                if (primary != null && secondary != null)
                    runLabels[run] = new PLPClassKey(primary, secondary);
            }

            // --- Step 2: Build protein Index, of the runs that have a label and so are written ---
            var proteinList = ExportedProteins(data, runLabels.Keys).ToList();
            proteinList.Sort(StringComparer.OrdinalIgnoreCase);

            var index = new SparseMatrixIndexParserV2();
            var proteinToId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < proteinList.Count; i++)
            {
                int id = i + 1;
                index.Add(new SparseMatrixIndexParserV2.Index
                {
                    ID = id,
                    Name = proteinList[i],
                    Description = DescriptionOf(proteinList[i], fastaAnnotations)
                });
                proteinToId[proteinList[i]] = id;
            }

            var classNames = NameClasses(runLabels.Values, out string conflict)
                ?? throw new InvalidOperationException(conflict);
            var distinctLabels = runLabels.Values.Distinct().OrderBy(c => classNames[c], StringComparer.OrdinalIgnoreCase).ToList();
            var labelToInt = new Dictionary<PLPClassKey, int>();
            var classDescriptions = new Dictionary<int, string>();

            for (int i = 0; i < distinctLabels.Count; i++)
            {
                int classId = i + 1;
                labelToInt[distinctLabels[i]] = classId;
                classDescriptions[classId] = classNames[distinctLabels[i]];
            }

            // --- Step 3: Build SparseMatrix rows ---
            var sparseMatrix = new SparseMatrix { ClassDescriptionDictionary = classDescriptions };

            foreach (var run in selectedRuns)
            {
                if (!runLabels.TryGetValue(run, out var label))
                    continue;

                int classLabel = labelToInt[label];
                var rowData = new List<(int Dim, double Value)>();

                foreach (var kvp in data.ProteinQuantMatrix)
                {
                    if (proteinToId.TryGetValue(kvp.Key, out int proteinId) &&
                        kvp.Value.TryGetValue(run, out double quantValue) &&
                        quantValue > 0)
                    {
                        rowData.Add((proteinId, quantValue));
                    }
                }

                rowData.Sort((a, b) => a.Dim.CompareTo(b.Dim));
                sparseMatrix.theMatrixInRows.Add(new SparseMatrixRow(classLabel, rowData, run));
            }

            // --- Step 4: Assemble PatternLabProject ---
            string methods = string.Join(" \u00b7 ", ProteinFilterText.LinesForRuns(data, runLabels.Keys));
            var plp = new PatternLabProject(sparseMatrix, index, FileNotes(options.Description, options.SearchEngine, data, methods));

            return plp;
        }
    }
}

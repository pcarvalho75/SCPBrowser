using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Builds the "Classification confidence" figure (Mode B, full-reference display): every cell is scored against
    /// per-class reference profiles built from ALL cells of each class (including itself), using the app's SELECTED
    /// classifier. This visualises the confidence STRUCTURE of the loaded dataset: a strong diagonal block per class,
    /// with secondary shading where classes are proteomically similar (e.g. an isogenic pair).
    ///
    /// HONESTY: this is a DISPLAY of the classification on its own reference, NOT a held-out performance estimate.
    /// Because each cell contributes to its own class's reference, confidence reads cleaner than the cross-validated
    /// number. The scores are relative, softmax-normalised assignment scores, not calibrated probabilities. Held-out
    /// accuracy comes from the separate cross-validated benchmark, never from this figure.
    /// </summary>
    public static class ConfidenceMapBuilder
    {
        /// <summary>The number of cells up to which the held-out pass leaves out one cell at a time.</summary>
        private const int HeldOutLeaveOneOutCells = 150;

        public sealed class CellRow
        {
            public string Run { get; set; }
            public string TrueLabel { get; set; }
            public string Predicted { get; set; }          // Mode B (full-reference) call
            public double[] Scores { get; set; }           // Mode B assignment scores, aligned with Classes
            public double Margin { get; set; }             // Mode B: top minus runner-up

            /// <summary>Held-out (cross-validated) call, computed against a reference built WITHOUT this cell's fold.
            /// This is what the correct/wrong colour reflects: Mode B alone classifies almost every cell correctly.</summary>
            public string HeldOutPredicted { get; set; }
            public bool HeldOutCorrect { get; set; } = true;
            /// <summary>False if the held-out pass never actually classified this cell (so it must not be shown as
            /// "correct": a silent held-out failure would otherwise render an all-blue, zero-error figure).</summary>
            public bool HeldOutEvaluated { get; set; }

            public bool Correct => string.Equals(Predicted, TrueLabel, StringComparison.OrdinalIgnoreCase);
        }

        public sealed class Result
        {
            public List<string> Classes { get; set; } = new();
            public List<CellRow> Rows { get; set; } = new();   // grouped by TrueLabel, then run
            public string Method { get; set; }
            public string ScorerLabel { get; set; }

            /// <summary>
            /// False for the Profile method, whose scores are Spearman correlations and whose margin is its decision
            /// margin; true for the methods whose scores are class probabilities between 0 and 1.
            /// </summary>
            public bool ScoresAreProbabilities { get; set; } = true;
            /// <summary>The scores the colour scale runs between (0 and 1 for probabilities, the lowest and highest
            /// correlation shown for the Profile method).</summary>
            public double ScoreLow { get; set; }
            public double ScoreHigh { get; set; } = 1.0;
            /// <summary>The top of the margin axis (1 for probabilities; for the Profile method, the largest margin
            /// rounded up).</summary>
            public double MarginHigh { get; set; } = 1.0;

            /// <summary>Why the held-out pass could not run at all; null when it ran.</summary>
            public string HeldOutError { get; set; }

            /// <summary>
            /// What the red ticks and the point colours rest on, with the number of cells they say nothing about, so that a
            /// cell without a tick is never taken for a correct one it is not.
            /// </summary>
            public string DescribeHeldOut()
            {
                int evaluated = Rows.Count(x => x.HeldOutEvaluated), missing = Rows.Count - evaluated;
                string why = HeldOutError == null ? "" : $" The reason given: {HeldOutError.TrimEnd('.')}.";
                if (evaluated == 0)
                    return $"Held-out validation could not be computed for this dataset, so no correct/wrong marks are shown: the colours reflect on-reference confidence only.{why}";
                string note = $"The held-out calls ({(Rows.Count <= HeldOutLeaveOneOutCells ? "leave-one-out" : "5 folds")}) use the project's key markers, exclusions and priors, which Evaluate Classifier leaves out.";
                return missing == 0 ? note
                    : note + $" {missing} of {Rows.Count} cells have no held-out call (no call was made) and carry no mark; that does not mean they are correct.";
            }
        }

        public static Result Compute(ProteomicsData data, string method,
            HashSet<string> includeConditions = null,
            Dictionary<string, HashSet<string>> keyMarkers = null,
            HashSet<string> excludedCellTypes = null,
            Dictionary<string, double> priorWeights = null,
            IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> markerOptions = null)
        {
            var labelMap = new Dictionary<string, string>(RunIdentity.Comparer);
            foreach (var kv in data.BiologicalConditionPerFile)
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                if (includeConditions != null && includeConditions.Count > 0 && !includeConditions.Contains(kv.Value)) continue;
                labelMap[kv.Key] = kv.Value.Trim();
            }
            if (labelMap.Count == 0) throw new InvalidOperationException("No labelled cells to display.");

            var parsed = new ReferenceDataService().BuildProteomicReference(data, labelMap);
            if (parsed?.CellTypeProfiles == null || parsed.CellTypeProfiles.Count < 2)
                throw new InvalidOperationException("Need at least two conditions to build a confidence map.");

            var db = TranscriptomicDatabase.FromParsed(parsed);

            IClassifier clf = ClassifierMethods.WithMarkerOptions(ClassifierMethods.Create(method, db), markerOptions);
            bool profile = clf.MethodName == ClassifierMethods.Profile;

            var classes = db.CellTypeProfiles.Keys.OrderBy(c => c, StringComparer.Ordinal).ToList();
            int idxOf(string c) => classes.IndexOf(c);

            var rows = new List<CellRow>();
            foreach (var kv in labelMap.OrderBy(k => k.Value, StringComparer.Ordinal).ThenBy(k => k.Key, StringComparer.Ordinal))
            {
                var ab = CellTypeClassificationManager.ExtractProteinAbundances(data, kv.Key);
                if (ab.Count == 0) continue;

                var pred = clf.PredictCellType(ab, keyMarkers, excludedCellTypes, priorWeights);
                // A class the result does not score (excluded, or too few shared genes for the Profile method) stays
                // NaN and is drawn apart, never as a score of zero.
                var scores = Enumerable.Repeat(double.NaN, classes.Count).ToArray();
                foreach (var s in pred.Scores)
                {
                    int i = idxOf(s.Key);
                    if (i >= 0) scores[i] = s.Value.CompositeScore;
                }
                var top2 = scores.Where(x => !double.IsNaN(x)).OrderByDescending(x => x).Take(2).ToArray();
                rows.Add(new CellRow
                {
                    Run = kv.Key,
                    TrueLabel = kv.Value,
                    Predicted = pred.TopCellType,
                    Scores = scores,
                    // The Profile method's margin is its decision margin (the call's lead after the key markers), which
                    // is what its call rests on, and none for a call with no runner-up; the other methods' is the gap
                    // between their two highest probabilities.
                    Margin = profile ? (ClassifierMethods.HasNoMargin(pred) ? double.NaN : pred.Confidence)
                           : top2.Length >= 2 ? top2[0] - top2[1] : (top2.Length == 1 ? top2[0] : 0)
                });
            }

            // Held-out (cross-validated) correctness: Mode B classifies every cell correctly by construction (each
            // cell helped build its own reference), so the correct/wrong marks would be meaningless. A stratified
            // 5-fold pass classifies each cell against a reference built WITHOUT its fold: the honest error signal.
            string heldOutError = null;
            try
            {
                var rowByRun = rows.ToDictionary(r => r.Run, r => r, RunIdentity.Comparer);
                ComputeHeldOut(data, labelMap, method, keyMarkers, excludedCellTypes, priorWeights, markerOptions, rowByRun);
            }
            catch (Exception ex) { heldOutError = ex.GetBaseException().Message; }   // the figure is still worth showing; it says why

            var finite = rows.SelectMany(x => x.Scores).Where(v => !double.IsNaN(v)).ToList();
            double low = profile && finite.Count > 0 ? finite.Min() : 0.0;
            double high = profile && finite.Count > 0 ? finite.Max() : 1.0;
            if (!(high > low)) high = low + 1e-6;
            // The axis reaches the largest margin a call has; a call with no margin (no runner-up) does not set it.
            var margins = rows.Select(x => x.Margin).Where(m => !double.IsNaN(m)).ToList();
            double marginTop = profile ? Math.Ceiling(Math.Max(1e-6, margins.Count > 0 ? margins.Max() : 0) * 100) / 100 : 1.0;

            return new Result
            {
                ScoresAreProbabilities = !profile,
                ScoreLow = low,
                ScoreHigh = high,
                MarginHigh = marginTop,
                HeldOutError = heldOutError,
                Classes = classes,
                Rows = rows,
                Method = clf.MethodName,
                ScorerLabel = clf.MethodName == ClassifierMethods.Profile
                    ? "Profile correlation (Spearman against each class profile; key markers counted again for the two closest classes)"
                    : clf.MethodName == "Quantitative"
                    ? "QScore classifier (margin specificity + rank enrichment + detection likelihood)"
                    : "Standard four-metric scorer"
            };
        }

        /// <summary>
        /// Held-out classification filling HeldOutCorrect/HeldOutPredicted per cell. Uses leave-one-out for modest
        /// cell counts (deterministic, matches the cross-validated benchmark) and stratified 5-fold above a size
        /// cutoff so the compute stays bounded on large datasets.
        /// </summary>
        private static void ComputeHeldOut(ProteomicsData data, Dictionary<string, string> labelMap, string method,
            Dictionary<string, HashSet<string>> keyMarkers, HashSet<string> excluded, Dictionary<string, double> priors,
            IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> markerOptions,
            Dictionary<string, CellRow> rowByRun)
        {
            // Build the fold assignment: LOOCV (each cell its own fold) when small; stratified 5-fold otherwise.
            const int kFolds = 5;
            var byClass = labelMap.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                                  .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList(), StringComparer.OrdinalIgnoreCase);

            var foldOf = new Dictionary<string, int>(RunIdentity.Comparer);
            int folds;
            if (labelMap.Count <= HeldOutLeaveOneOutCells)
            {
                folds = labelMap.Count;
                int idx = 0;
                foreach (var run in labelMap.Keys.OrderBy(r => r, StringComparer.Ordinal)) foldOf[run] = idx++;
            }
            else
            {
                folds = kFolds;
                var rng = new Random(1);   // app code (not a workflow script): a fixed seed is deterministic
                foreach (var c in byClass.OrderBy(c => c.Key, StringComparer.Ordinal))
                {
                    var shuffled = c.Value.OrderBy(_ => rng.Next()).ToList();
                    for (int i = 0; i < shuffled.Count; i++) foldOf[shuffled[i]] = i % kFolds;
                }
            }

            for (int f = 0; f < folds; f++)
            {
                var testRuns = new HashSet<string>(foldOf.Where(kv => kv.Value == f).Select(kv => kv.Key), RunIdentity.Comparer);
                if (testRuns.Count == 0) continue;
                var trainMap = labelMap.Where(kv => !testRuns.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);

                var parsed = new ReferenceDataService().BuildProteomicReference(data, trainMap);
                if (parsed?.CellTypeProfiles == null || parsed.CellTypeProfiles.Count < 2) continue;
                var db = TranscriptomicDatabase.FromParsed(parsed);
                IClassifier clf = ClassifierMethods.WithMarkerOptions(ClassifierMethods.Create(method, db), markerOptions);

                foreach (var run in testRuns)
                {
                    if (!rowByRun.TryGetValue(run, out var row)) continue;
                    var ab = CellTypeClassificationManager.ExtractProteinAbundances(data, run);
                    if (ab.Count == 0) continue;
                    var pred = clf.PredictCellType(ab, keyMarkers, excluded, priors);
                    if (pred?.TopCellType == null) continue;
                    row.HeldOutPredicted = pred.TopCellType;
                    row.HeldOutCorrect = string.Equals(pred.TopCellType, row.TrueLabel, StringComparison.OrdinalIgnoreCase);
                    row.HeldOutEvaluated = true;
                }
            }
        }

        // ---- Rendering (self-contained HTML with inline SVG; the heatmap is also extractable as a standalone SVG) --

        private static readonly string[] Seq =
        {
            "#f4f7fb", "#cde2fb", "#b7d3f6", "#9ec5f4", "#86b6ef", "#6da7ec", "#5598e7",
            "#3987e5", "#2a78d6", "#256abf", "#1c5cab", "#184f95", "#104281", "#0d366b"
        };

        /// <param name="searchEngines">The search engines of the project (Orion or DIA-NN, with versions), named in the subtitle; none when null.</param>
        public static string BuildHtml(Result r, string datasetName = null, string searchEngines = null)
        {
            string svg = HeatmapSvg(r, out int svgW, out int svgH);
            string margin = MarginSvg(r);
            string heldOutNote = TextEscape.Markup(r.DescribeHeldOut());
            if (r.Rows.Any(x => !x.HeldOutEvaluated)) heldOutNote = $"<strong>{heldOutNote}</strong>";

            var sb = new StringBuilder();
            sb.Append($@"<!doctype html><html lang=""en""><head><meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width, initial-scale=1"">
<title>Classification confidence: {TextEscape.Markup(datasetName ?? "SCPBrowser")}</title>
<style>
 /* Fixed white-background light theme: these figures are exported for white-page manuscripts. */
 :root {{ color-scheme: light; --surface:#ffffff; --plane:#ffffff; --ink:#111111; --ink2:#444444; --muted:#6b6b6b; --rule:#dcdcdc; }}
 body {{ margin:0; background:var(--plane); color:var(--ink); font:14px/1.55 -apple-system,'Segoe UI',Roboto,Arial,sans-serif; }}
 .wrap {{ max-width:1000px; margin:0 auto; padding:28px 22px 60px; }}
 h1 {{ font-size:21px; margin:0 0 4px; letter-spacing:-.01em; }}
 .sub {{ color:var(--ink2); font-size:13px; margin:0 0 20px; }}
 .fig {{ background:var(--surface); border:1px solid var(--rule); border-radius:8px; padding:16px 16px 12px; margin:0 0 18px; }}
 .cap {{ color:var(--ink2); font-size:12.5px; margin:8px 0 0; }}
 .scroll {{ overflow-x:auto; }}
 .note {{ background:#fbfbf9; border:1px solid var(--rule); border-left:3px solid #d9820a; border-radius:6px; padding:12px 14px; color:var(--ink2); font-size:12.5px; }}
 text {{ font-family:inherit; }}
</style></head><body><div class=""wrap"">
<h1>Classification confidence</h1>
<p class=""sub"">{TextEscape.Markup(datasetName ?? "")}{(datasetName == null ? "" : " · ")}{EvaluationReportBuilder.SearchEngineInSubtitle(searchEngines)}{r.Rows.Count} cells · {r.Classes.Count} classes · {TextEscape.Markup(r.ScorerLabel)}</p>

<div class=""note""><strong>What this shows.</strong> {(r.ScoresAreProbabilities ? "Relative assignment scores (softmax-normalised across classes), <em>not</em> calibrated probabilities." : "The Spearman correlation of each cell with each class profile, not a probability; a class the cell could not be scored against is hatched.")} Each cell is scored against per-class references built from the loaded dataset: a display of the
classification on its own reference, <strong>distinct from held-out accuracy</strong> (which comes from the cross-validated benchmark).
Because each cell contributes to its own class's reference, confidence reads cleaner here than in cross-validation.</div>
<div style=""height:14px""></div>

<div class=""fig""><h2 style=""font-size:15px;margin:0 0 2px"">Per-cell confidence across candidate classes</h2>
<p class=""cap"" style=""margin:0 0 10px"">Rows = cells grouped by assigned condition; columns = candidate classes. Colour intensity = {(r.ScoresAreProbabilities ? "assignment score" : "Spearman correlation, from the lowest to the highest shown")} against the full-dataset reference (Mode B display). A red tick on the right of a row flags a cell the classifier <strong>misclassifies out-of-sample</strong> (held-out cross-validation): the honest error signal, since Mode B scores almost every cell confidently on its own reference. {heldOutNote}</p>
<div class=""scroll"">{svg}</div></div>

<div class=""fig""><h2 style=""font-size:15px;margin:0 0 2px"">Assignment margin by condition</h2>
<p class=""cap"" style=""margin:0 0 10px"">{(r.ScoresAreProbabilities ? "Top score minus runner-up" : "Decision margin: the call's correlation minus the runner-up's, with the key markers counted again for the two closest classes, on its own scale")}, per cell (Mode B). Large margins = confident calls. Each point is coloured by its <strong>held-out</strong> (cross-validated) outcome, blue if classified correctly out-of-sample and red if not, so a confident-looking cell that is nonetheless red is one the classifier confuses with a proteomically similar class.</p>
<div class=""scroll"">{margin}</div></div>

</div></body></html>");
            return sb.ToString();
        }

        /// <summary>
        /// The text in lines no wider than <paramref name="width"/> pixels in the figure's fonts, broken between words. The
        /// width of a character is a little above the average of Segoe UI and Arial, so that a line never leaves the picture.
        /// </summary>
        private static List<string> Wrap(string text, int width, int fontSize, bool bold = false)
        {
            int columns = Math.Max(20, (int)(width / (fontSize * (bold ? 0.60 : 0.54))));
            var lines = new List<string>();
            var line = new StringBuilder();
            foreach (string word in text.Split(' '))
            {
                if (line.Length > 0 && line.Length + 1 + word.Length > columns)
                {
                    lines.Add(line.ToString());
                    line.Clear();
                }
                if (line.Length > 0) line.Append(' ');
                line.Append(word);
            }
            if (line.Length > 0) lines.Add(line.ToString());
            return lines;
        }

        /// <summary>The heatmap alone, as a standalone SVG document (publication-ready vector export).</summary>
        public static string HeatmapStandaloneSvg(Result r)
        {
            string inner = HeatmapSvg(r, out int w, out int h);

            // The honesty context must travel WITH the vector file (it leaves the HTML behind), so embed a title, the
            // scorer label, the caveat and a legend as <text>/<rect> above and below the heatmap, wrapped to its width.
            const int margin = 14;
            bool ticks = r.Rows.Any(x => x.HeldOutEvaluated);
            var heading = Wrap("Classification confidence: " + r.ScorerLabel, w - 2 * margin, 14, bold: true);
            var caption = Wrap($"Colour = {(r.ScoresAreProbabilities ? "assignment score" : "Spearman correlation (hatched: not scored)")} on the full-dataset reference (a display, NOT held-out accuracy).", w - 2 * margin, 11);
            var notes = Wrap((ticks ? "Red ticks = cells misclassified out-of-sample. " : "") + r.DescribeHeldOut(), w - 2 * margin, 11);

            int y = 4;
            string Lines(IEnumerable<string> lines, int size, string weight, string fill, int x = margin) => string.Concat(lines.Select(line =>
                $@"<text x=""{x}"" y=""{y += size + 3}"" font-size=""{size}"" font-weight=""{weight}"" fill=""{fill}"">{TextEscape.Markup(line)}</text>"));
            string title = Lines(heading, 14, "700", "#111111") + Lines(caption, 11, "400", "#444444");
            int extraTop = y + 9;
            y = h + extraTop;
            string legend = (ticks ? $@"<rect x=""{margin - 9}"" y=""{y + 5}"" width=""5"" height=""9"" fill=""#d03b3b""/>" : "") + Lines(notes, 11, "400", "#444444");
            int extraBottom = y + 10 - h - extraTop;

            // White figure surface + matching inks (manuscript pages are white), then shift down for the title band.
            inner = inner
                .Replace("var(--ink)", "#111111").Replace("var(--ink2)", "#444444")
                .Replace("var(--muted)", "#6b6b6b").Replace("var(--surface)", "#ffffff").Replace("var(--rule)", "#dcdcdc");
            // Give the whole vector an explicit white background rect so it isn't transparent when placed on a slide.
            // Replace the opening <svg ...> so the viewBox/height include the extra bands, then wrap the body in a <g>.
            inner = System.Text.RegularExpressions.Regex.Replace(inner, @"^<svg viewBox=""0 0 (\d+) (\d+)"" width=""\d+"" height=""\d+""",
                m => $@"<svg xmlns=""http://www.w3.org/2000/svg"" font-family=""Segoe UI, Arial, sans-serif"" viewBox=""0 0 {m.Groups[1].Value} {int.Parse(m.Groups[2].Value) + extraTop + extraBottom}"" width=""{m.Groups[1].Value}"" height=""{int.Parse(m.Groups[2].Value) + extraTop + extraBottom}""");
            int tagEnd = inner.IndexOf('>');   // end of the opening <svg ...> tag
            string bg = @"<rect x=""0"" y=""0"" width=""100%"" height=""100%"" fill=""#ffffff""/>";
            inner = inner.Substring(0, tagEnd + 1) + bg + title + $@"<g transform=""translate(0,{extraTop})"">" + inner.Substring(tagEnd + 1);
            inner = inner.Replace("</svg>", "</g>" + legend + "</svg>");

            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + inner;
        }

        private static string HeatmapSvg(Result r, out int w, out int h)
        {
            int n = r.Classes.Count;
            int cellRows = r.Rows.Count;
            int colW = Math.Max(64, 520 / Math.Max(1, n));
            int rowH = cellRows <= 120 ? 6 : Math.Max(2, 720 / cellRows);
            const int padL = 96, padT = 64, padR = 150;
            int gridH = cellRows * rowH;
            w = padL + n * colW + padR;
            h = padT + gridH + 30;

            var sb = new StringBuilder();
            sb.Append($@"<svg viewBox=""0 0 {w} {h}"" width=""{w}"" height=""{h}"" role=""img"">");
            // Hatching for a class a cell was not scored against, so it never reads as a low score.
            sb.Append(@"<defs><pattern id=""notScored"" width=""5"" height=""5"" patternUnits=""userSpaceOnUse"" patternTransform=""rotate(45)""><rect width=""5"" height=""5"" fill=""#ffffff""/><line x1=""0"" y1=""0"" x2=""0"" y2=""5"" stroke=""#9ca3af"" stroke-width=""2""/></pattern></defs>");

            // Column headers
            sb.Append($@"<text x=""{padL + n * colW / 2}"" y=""20"" text-anchor=""middle"" font-size=""12"" font-weight=""600"" fill=""var(--ink2)"">candidate class</text>");
            for (int j = 0; j < n; j++)
                sb.Append($@"<text x=""{padL + j * colW + colW / 2}"" y=""{padT - 8}"" text-anchor=""middle"" font-size=""11.5"" fill=""var(--ink2)"">{TextEscape.Markup(r.Classes[j])}</text>");

            // Rows, drawn per group so we can label + separate groups.
            int y = padT, gStart = 0;
            string curGroup = null;
            void FlushGroupLabel(int groupStart, int groupEnd, string label)
            {
                int midY = padT + (groupStart + groupEnd) / 2 * rowH;
                sb.Append($@"<text x=""{padL - 10}"" y=""{midY + 4}"" text-anchor=""end"" font-size=""11.5"" font-weight=""600"" fill=""var(--ink)"">{TextEscape.Markup(label)}</text>");
            }

            for (int i = 0; i < cellRows; i++)
            {
                var row = r.Rows[i];
                if (row.TrueLabel != curGroup)
                {
                    if (curGroup != null) FlushGroupLabel(gStart, i, curGroup);
                    // separator line above the new group (except first)
                    if (i > 0) sb.Append($@"<line x1=""{padL}"" y1=""{padT + i * rowH}"" x2=""{padL + n * colW}"" y2=""{padT + i * rowH}"" stroke=""var(--surface)"" stroke-width=""2""/>");
                    curGroup = row.TrueLabel; gStart = i;
                }
                for (int j = 0; j < n; j++)
                {
                    double v = row.Scores[j];
                    // Scores run from ScoreLow to ScoreHigh (0 to 1 for probabilities); clamp defensively so a figure can
                    // never index out of range. A class the cell was not scored against is hatched.
                    string fill;
                    if (double.IsNaN(v)) fill = "url(#notScored)";
                    else
                    {
                        double t = (v - r.ScoreLow) / (r.ScoreHigh - r.ScoreLow);
                        int ci = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, t)) * (Seq.Length - 1));
                        fill = Seq[Math.Max(0, Math.Min(Seq.Length - 1, ci))];
                    }
                    sb.Append($@"<rect x=""{padL + j * colW}"" y=""{padT + i * rowH}"" width=""{colW}"" height=""{rowH}"" fill=""{fill}""/>");
                }
                // Flag cells misclassified OUT-OF-SAMPLE (held-out) with a red tick: the honest error signal, since
                // Mode B classifies almost every cell correctly by construction. Only cells actually evaluated
                // out-of-sample can be flagged; an un-evaluated cell gets no tick (never shown as "correct").
                if (row.HeldOutEvaluated && !row.HeldOutCorrect)
                    sb.Append($@"<rect x=""{padL + n * colW}"" y=""{padT + i * rowH}"" width=""5"" height=""{Math.Max(2, rowH)}"" fill=""#d03b3b""/>");
            }
            if (curGroup != null) FlushGroupLabel(gStart, cellRows, curGroup);

            // Column separators
            for (int j = 0; j <= n; j++)
                sb.Append($@"<line x1=""{padL + j * colW}"" y1=""{padT}"" x2=""{padL + j * colW}"" y2=""{padT + gridH}"" stroke=""var(--surface)"" stroke-width=""1.5""/>");
            sb.Append($@"<rect x=""{padL}"" y=""{padT}"" width=""{n * colW}"" height=""{gridH}"" fill=""none"" stroke=""var(--rule)"" stroke-width=""1""/>");

            // Colorbar (right)
            int cbX = padL + n * colW + 34, cbY = padT, cbW = 14, cbH = Math.Min(gridH, 220);
            for (int s = 0; s < cbH; s++)
            {
                double t = 1.0 - (double)s / cbH;
                string fill = Seq[Math.Min(Seq.Length - 1, (int)Math.Round(t * (Seq.Length - 1)))];
                sb.Append($@"<rect x=""{cbX}"" y=""{cbY + s}"" width=""{cbW}"" height=""1"" fill=""{fill}""/>");
            }
            sb.Append($@"<rect x=""{cbX}"" y=""{cbY}"" width=""{cbW}"" height=""{cbH}"" fill=""none"" stroke=""var(--rule)"" stroke-width=""1""/>");
            string top = r.ScoresAreProbabilities ? "1.0" : r.ScoreHigh.ToString("F3", CultureInfo.InvariantCulture);
            string bottom = r.ScoresAreProbabilities ? "0.0" : r.ScoreLow.ToString("F3", CultureInfo.InvariantCulture);
            sb.Append($@"<text x=""{cbX + cbW + 6}"" y=""{cbY + 9}"" font-size=""10.5"" fill=""var(--muted)"">{top}</text>");
            sb.Append($@"<text x=""{cbX + cbW + 6}"" y=""{cbY + cbH}"" font-size=""10.5"" fill=""var(--muted)"">{bottom}</text>");
            sb.Append($@"<text transform=""translate({cbX + cbW + 40},{cbY + cbH / 2}) rotate(-90)"" text-anchor=""middle"" font-size=""11"" fill=""var(--ink2)"">{(r.ScoresAreProbabilities ? "assignment score (relative)" : "Spearman correlation")}</text>");
            if (r.Rows.Any(x => x.Scores.Any(double.IsNaN)))
            {
                sb.Append($@"<rect x=""{cbX}"" y=""{cbY + cbH + 14}"" width=""{cbW}"" height=""{cbW}"" fill=""url(#notScored)"" stroke=""var(--rule)"" stroke-width=""1""/>");
                sb.Append($@"<text x=""{cbX + cbW + 6}"" y=""{cbY + cbH + 25}"" font-size=""10.5"" fill=""var(--muted)"">not scored</text>");
            }
            sb.Append($@"<text transform=""translate(18,{padT + gridH / 2}) rotate(-90)"" text-anchor=""middle"" font-size=""12"" font-weight=""600"" fill=""var(--ink2)"">cells (grouped by assigned condition)</text>");

            sb.Append("</svg>");
            return sb.ToString();
        }

        private static string MarginSvg(Result r)
        {
            var byClass = r.Rows.GroupBy(x => x.TrueLabel).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            bool anyWrong = r.Rows.Any(x => x.HeldOutEvaluated && !x.HeldOutCorrect);
            bool anyUneval = r.Rows.Any(x => !x.HeldOutEvaluated);

            const int padL = 96, legendH = 24, colGap = 8, plotH = 190, padB = 40;
            int padT = legendH + 10;           // the plot starts below the legend band, so nothing overlaps the data
            int colW = 120;
            int w = padL + byClass.Count * (colW + colGap) + 20, h = padT + plotH + padB;

            var sb = new StringBuilder();
            sb.Append($@"<svg viewBox=""0 0 {w} {h}"" width=""{w}"" height=""{h}"" role=""img"">");

            // Legend: a dedicated band above the plot (left-aligned), so it never sits on top of the points.
            int ly = 15, lgx = padL;
            void LegendItem(string colour, string label)
            {
                sb.Append($@"<circle cx=""{lgx + 4}"" cy=""{ly - 3}"" r=""4"" fill=""{colour}""/>");
                sb.Append($@"<text x=""{lgx + 13}"" y=""{ly}"" font-size=""11"" fill=""var(--ink2)"">{label}</text>");
                lgx += 20 + (int)(label.Length * 6.2) + 18;
            }
            LegendItem("#2a78d6", "correct (held-out)");
            if (anyWrong) LegendItem("#d03b3b", "misclassified (held-out)");
            if (anyUneval) LegendItem("#9ca3af", "not evaluated");

            for (int t = 0; t <= 4; t++)
            {
                int yy = padT + plotH - (int)(plotH * t / 4.0);
                sb.Append($@"<line x1=""{padL}"" y1=""{yy}"" x2=""{w - 20}"" y2=""{yy}"" stroke=""var(--rule)"" stroke-width=""1""/>");
                string tick = r.ScoresAreProbabilities ? $"{t * 25}%" : (r.MarginHigh * t / 4.0).ToString("F3", CultureInfo.InvariantCulture);
                sb.Append($@"<text x=""{padL - 8}"" y=""{yy + 4}"" text-anchor=""end"" font-size=""10.5"" fill=""var(--muted)"">{tick}</text>");
            }
            var rng = new Random(11);
            for (int gi = 0; gi < byClass.Count; gi++)
            {
                var g = byClass[gi];
                int cx = padL + gi * (colW + colGap) + colW / 2;
                foreach (var row in g)
                {
                    if (double.IsNaN(row.Margin)) continue;   // a call with no margin has no point on this axis
                    double jitter = (rng.NextDouble() - 0.5) * (colW - 24);
                    int px = (int)(cx + jitter);
                    int py = padT + plotH - (int)(plotH * Math.Max(0, Math.Min(1, row.Margin / r.MarginHigh)));
                    // Colour by HELD-OUT correctness (out-of-sample). Cells the held-out pass didn't evaluate are
                    // drawn neutral grey rather than implied correct.
                    string fill = !row.HeldOutEvaluated ? "#9ca3af" : (row.HeldOutCorrect ? "#2a78d6" : "#d03b3b");
                    sb.Append($@"<circle cx=""{px}"" cy=""{py}"" r=""2.8"" fill=""{fill}"" fill-opacity=""0.8""/>");
                }
                sb.Append($@"<text x=""{cx}"" y=""{padT + plotH + 16}"" text-anchor=""middle"" font-size=""11"" fill=""var(--ink2)"">{TextEscape.Markup(g.Key)}</text>");
            }
            sb.Append($@"<text transform=""translate(16,{padT + plotH / 2}) rotate(-90)"" text-anchor=""middle"" font-size=""11"" fill=""var(--ink2)"">{(r.ScoresAreProbabilities ? "margin (top − runner-up)" : "decision margin")}</text>");
            sb.Append("</svg>");
            return sb.ToString();
        }
    }
}

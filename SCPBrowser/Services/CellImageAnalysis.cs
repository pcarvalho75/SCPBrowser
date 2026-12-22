using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What the image analysis of a cellenONE run did. A null count is an analysis that was not made, which is not the same
    /// as one that found nothing; <see cref="Problems"/> says why, one plain sentence each.
    /// </summary>
    /// <param name="Cells">The run's cells.</param>
    /// <param name="Checked">Cells whose image was checked for doublets, or null when no check was made.</param>
    /// <param name="Doublets">Cells found to hold two cells or more, or null when no check was made.</param>
    /// <param name="Profiled">Cells given phenotype features, or null when none could be computed.</param>
    public sealed record CellImageReport(int Cells, int? Checked, int? Doublets, int? Profiled, IReadOnlyList<string> Problems)
    {
        /// <summary>The outcome of analysing <paramref name="what"/> (plate "P1") in one line, with what was not done.</summary>
        public string Describe(string what)
        {
            string problems = Problems.Count == 0 ? "" : " " + string.Join(" ", Problems);
            if (Doublets == null && Profiled == null)
                return $"Nothing was analysed for {what}; its earlier flags are unchanged.{problems}";
            string doublets = Doublets == null
                ? "doublets not checked, the earlier flags are unchanged"
                : $"{CountText.Of(Doublets.Value, "doublet")} flagged" + (Checked < Cells ? $" in the {Checked} of {Cells} cells checked" : "");
            string features = Profiled == null ? "phenotype features not updated" : "phenotype features updated";
            return $"Reanalyzed {what}: {doublets}; {features}.{problems}";
        }
    }

    /// <summary>
    /// The one way the images of a cellenONE run are analysed, for its import and for Reanalyze: the doublet check
    /// (<see cref="CellImageAnalysisService"/>), then the phenotype features (<see cref="CellPhenotypeService"/>), on one
    /// reading of the images. An analysis that cannot be made or fails never throws, except when cancelled: the report says
    /// so, and what an earlier analysis stored stays.
    /// </summary>
    public static class CellImageAnalysis
    {
        public static async Task<CellImageReport> AnalyzeRunAsync(string projectDbPath, int cellenOneRunId,
            IProgress<string>? progress = null, CancellationToken ct = default)
        {
            CellImageRunInputs? images;
            try
            {
                images = await CellImageRunInputs.LoadAsync(projectDbPath, cellenOneRunId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return NotMade(0, $"The run's images could not be read ({ex.Message}), so its cells were not checked for doublets.");
            }
            if (images == null)
                return NotMade(0, "The run has no background image, so its cells cannot be checked for doublets.");
            if (images.Cells.Count == 0)
                return NotMade(images.RunCells, "The run has no cell images, so its cells cannot be checked for doublets.");

            var problems = new List<string>();
            DoubletCheck? check = null;
            try
            {
                check = await new CellImageAnalysisService(projectDbPath).AnalyzeRunAsync(cellenOneRunId, progress, ct, images);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"The doublet check failed ({ex.Message}), so no cell was checked for doublets.");
            }
            if (check is { UnreadableDrops.Count: > 0 })
                problems.Add($"{CountText.Of(check.UnreadableDrops.Count, "cell image")} could not be read, so {CountText.Noun(check.UnreadableDrops.Count, "that cell was", "those cells were")} not checked for doublets: " +
                             $"drop {string.Join(", ", check.UnreadableDrops.Take(10))}{(check.UnreadableDrops.Count > 10 ? ", ..." : "")}.");
            int withoutImage = images.RunCells - images.Cells.Count;
            if (withoutImage > 0)
                problems.Add($"{withoutImage} of {images.RunCells} cells have no brightfield image, so they were not checked for doublets.");

            int? profiled = null;
            try
            {
                var phenotype = await new CellPhenotypeService(projectDbPath).AnalyzeRunAsync(cellenOneRunId, progress, ct, images);
                if (phenotype != null && phenotype.Failed < images.Cells.Count)
                    profiled = phenotype.Profiled;
                if (phenotype is { Failed: > 0 })
                    problems.Add($"{CountText.Of(phenotype.Failed, "cell image")} could not be measured ({phenotype.FirstFailure}), so {(phenotype.Failed == 1 ? "that cell keeps the phenotype features it" : "those cells keep the phenotype features they")} had.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"The phenotype features could not be computed ({ex.Message}).");
            }
            bool made = check is { Checked: > 0 };
            return new CellImageReport(images.RunCells, made ? check!.Checked : null, made ? check!.Flagged : null, profiled, problems);
        }

        private static CellImageReport NotMade(int cells, string why) => new(cells, null, null, null, [why]);
    }
}

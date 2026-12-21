using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What one doublet check of a run's images did: how many cells it checked, how many of them hold two cells or more, and
    /// the drops whose image could not be read (those cells are not checked).
    /// </summary>
    public sealed record DoubletCheck(int Checked, int Flagged, IReadOnlyList<int> UnreadableDrops);

    /// <summary>
    /// Image-based doublet detection. For each isolated cell's brightfield (Trans) frame it background-subtracts
    /// the per-run background, thresholds the difference, finds connected components, and counts cell-sized blobs.
    /// The cell-size threshold is SELF-CALIBRATED per run (a fraction of the median single-cell blob area) so it
    /// adapts to instrument/magnification. blob_count &gt;= 2 ⇒ likely doublet.
    ///
    /// This catches the doublets the instrument's own gating misses: it frequently detects a single object and
    /// isolates the drop while a second cell rides along unmeasured (validated: Male_neutrophils run reports
    /// n_objects=1 for every isolated cell, yet ~40% of frames clearly contain two cells).
    ///
    /// Runnable standalone (re-analyze with a different sensitivity without re-importing).
    /// </summary>
    public class CellImageAnalysisService : DatabaseServiceBase
    {
        // Tunable (validated defaults on the Male_neutrophils run).
        public int DiffThreshold { get; set; } = 22;     // background-subtract threshold, 0-255
        public int CandidateFloor { get; set; } = 120;   // min blob area to consider (px)
        public int MaxArea { get; set; } = 6000;         // max blob area (px)
        public double MinFill { get; set; } = 0.40;      // area / bbox-area: rejects thin edge/line artifacts
        public double CoCellFraction { get; set; } = 0.6;// a second object must be >= this x the median cell to count
        public int MinThreshold { get; set; } = 200;     // floor for the calibrated co-cell threshold (px)

        public CellImageAnalysisService(string projectDbPath) : base(projectDbPath) { }

        /// <summary>
        /// Computes and stores blob_count for every cell in a run whose image can be read; every other cell of the run has
        /// none after it (null: not checked, never one cell found). Null when the run has no background image, so nothing
        /// can be checked. The flags of an earlier check go in the transaction that writes the new ones: a run that cannot
        /// be checked, or none of whose images can be read, keeps them. Given <paramref name="inputs"/> (the run's images,
        /// read once for this and the phenotype profile), it reads nothing else; without them it reads the run itself.
        /// </summary>
        public async Task<DoubletCheck?> AnalyzeRunAsync(int cellenOneRunId, IProgress<string>? progress = null, CancellationToken ct = default,
            CellImageRunInputs? inputs = null)
        {
            inputs ??= await CellImageRunInputs.LoadAsync(_projectDbPath, cellenOneRunId, ct);
            if (inputs == null) return null; // no background: can't analyze

            var (bg, bw, bh) = inputs.Background;

            // Isolation ROI: only objects inside the ejection/sedimentation bounds are co-dispensed cells. Objects
            // elsewhere in the frame (the nozzle beyond the ejection/fire line, off-channel edges) are NOT co-isolated
            // and must not be counted, or the doublet rate is grossly inflated. Null bounds (runs predating zone
            // parsing) ⇒ whole frame, as before.
            int? ejBound = inputs.EjectionBound, sedBound = inputs.SedimentationBound;
            var items = inputs.Cells;

            // Pass 1: candidate blobs per cell.
            var perCell = new List<(int cellId, List<int> areas)>(items.Count);
            var unreadable = new List<int>();
            for (int i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                // A single image that cannot be decoded (cut short, damaged) must not leave the whole run unchecked.
                if (inputs.TryGray(i, out var image))
                    perCell.Add((items[i].CellId, CandidateAreas(image.Px, image.W, image.H, bg, bw, bh, ejBound, sedBound)));
                else
                    unreadable.Add(items[i].DropNo);
                if (i % 50 == 0) progress?.Report($"Analyzing images for doublets... {i}/{items.Count}");
            }
            if (perCell.Count == 0)
                return new DoubletCheck(0, 0, unreadable);

            // Self-calibrate the typical cell size, then the co-cell threshold.
            var tops = perCell.Where(p => p.areas.Count > 0).Select(p => p.areas[0]).OrderBy(a => a).ToList();
            int median = tops.Count > 0 ? tops[tops.Count / 2] : 400;
            int eff = Math.Max(MinThreshold, (int)(CoCellFraction * median));

            // Pass 2: persist blob_count.
            int flagged = 0;
            await WithConnectionAsync(async conn =>
            {
                using var tx = conn.BeginTransaction();
                using (var clear = conn.CreateCommand())
                {
                    clear.Transaction = tx;
                    clear.CommandText = "UPDATE isolated_cells SET blob_count = NULL WHERE cellenone_run_id = @r";
                    clear.Parameters.AddWithValue("@r", cellenOneRunId);
                    await clear.ExecuteNonQueryAsync();
                }
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE isolated_cells SET blob_count = @n WHERE cell_id = @c";
                var pN = cmd.Parameters.Add("@n", SqliteType.Integer);
                var pC = cmd.Parameters.Add("@c", SqliteType.Integer);
                foreach (var (cellId, areas) in perCell)
                {
                    int count = areas.Count(a => a >= eff);
                    if (count >= 2) flagged++;
                    pN.Value = count; pC.Value = cellId;
                    await cmd.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
            });

            int? cut = ejBound.HasValue && sedBound.HasValue ? Math.Max(ejBound.Value, sedBound.Value) : (ejBound ?? sedBound);
            string roi = cut.HasValue ? $", ROI x≤{cut}px (ejection line)" : ", whole frame (no bounds)";
            progress?.Report($"Doublet analysis: {flagged}/{perCell.Count} flagged (cell≈{median}px, threshold {eff}px{roi}).");
            return new DoubletCheck(perCell.Count, flagged, unreadable);
        }

        private List<int> CandidateAreas(byte[] fr, int w, int h, byte[] bg, int bw, int bh, int? ejBound, int? sedBound)
        {
            int W = Math.Min(w, bw), H = Math.Min(h, bh);
            var mask = new bool[w * h];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    if (Math.Abs(fr[y * w + x] - bg[y * bw + x]) > DiffThreshold)
                        mask[y * w + x] = true;
            return ConnectedComponents(mask, w, h)
                .Where(b => b.Area >= CandidateFloor && b.Area <= MaxArea && b.Fill >= MinFill
                            && InIsolationRoi((b.MinX + b.MaxX) / 2.0, (b.MinY + b.MaxY) / 2.0, ejBound, sedBound))
                .Select(b => b.Area)
                .OrderByDescending(a => a)
                .ToList();
        }

        /// <summary>True if a blob centroid lies inside the isolation corridor — the band on the along-channel X axis
        /// BETWEEN the two (vertical) zone boundary lines. Order-agnostic (ejection may be left or right of
        /// sedimentation depending on the run). Objects outside the band (the nozzle beyond the fire line, far edges)
        /// are excluded so only genuinely co-isolated cells count. Needs both bounds; missing either ⇒ no restriction.</summary>
        private static bool InIsolationRoi(double x, double y, int? ejBound, int? sedBound)
        {
            // Over-flagging junk (the nozzle, reflections) sits BEYOND the ejection/fire line at high X. Real
            // co-isolated cells lie at/before it and can sit anywhere down to the far-left channel start (the confirmed
            // doublet 2676 is at X≈35-87). So the rule is a single high-X cutoff = the OUTER (larger) boundary; no lower
            // cutoff, which would wrongly drop far-left real cells. A null bound ⇒ no restriction.
            int? cutoff = ejBound.HasValue && sedBound.HasValue ? Math.Max(ejBound.Value, sedBound.Value) : (ejBound ?? sedBound);
            return !cutoff.HasValue || x <= cutoff.Value;
        }

        private class Blob
        {
            public int Area, MinX, MinY, MaxX, MaxY;
            public double Fill => (double)Area / Math.Max(1, (MaxX - MinX + 1) * (MaxY - MinY + 1));
        }

        private static List<Blob> ConnectedComponents(bool[] mask, int w, int h)
        {
            var blobs = new List<Blob>();
            var visited = new bool[w * h];
            var stack = new Stack<int>();
            int[] dx = { -1, 0, 1, -1, 1, -1, 0, 1 }, dy = { -1, -1, -1, 0, 0, 1, 1, 1 };
            for (int i = 0; i < mask.Length; i++)
            {
                if (!mask[i] || visited[i]) continue;
                var b = new Blob { MinX = int.MaxValue, MinY = int.MaxValue, MaxX = int.MinValue, MaxY = int.MinValue };
                stack.Push(i); visited[i] = true;
                while (stack.Count > 0)
                {
                    int p = stack.Pop(); int px = p % w, py = p / w;
                    b.Area++;
                    if (px < b.MinX) b.MinX = px; if (px > b.MaxX) b.MaxX = px;
                    if (py < b.MinY) b.MinY = py; if (py > b.MaxY) b.MaxY = py;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = px + dx[k], ny = py + dy[k];
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        int np = ny * w + nx;
                        if (mask[np] && !visited[np]) { visited[np] = true; stack.Push(np); }
                    }
                }
                blobs.Add(b);
            }
            return blobs;
        }
    }
}

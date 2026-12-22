using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What the image analysis of one cellenONE run reads: the run's background image, its ejection and sedimentation
    /// bounds, and every cell's Trans image with its position and diameter. The doublet detector
    /// (<see cref="CellImageAnalysisService"/>) and the phenotype profiler (<see cref="CellPhenotypeService"/>) both start
    /// from it. Each image is decoded to gray the first time it is asked for and kept, so the two given the same inputs
    /// decode every image once between them.
    /// </summary>
    public sealed class CellImageRunInputs
    {
        /// <summary>A cell with a Trans image: its id, its drop number, its position in the image and its diameter (when known), and the image.</summary>
        public sealed record Cell(int CellId, int DropNo, double? ImageX, double? ImageY, double? Diameter, byte[] Png);

        private readonly (byte[] Px, int W, int H)?[] _gray;

        private CellImageRunInputs((byte[] Px, int W, int H) background, int? ejectionBound, int? sedimentationBound, List<Cell> cells, int runCells)
        {
            RunCells = runCells;
            Background = background;
            EjectionBound = ejectionBound;
            SedimentationBound = sedimentationBound;
            Cells = cells;
            _gray = new (byte[] Px, int W, int H)?[cells.Count];
        }

        /// <summary>The run's background, in gray.</summary>
        public (byte[] Px, int W, int H) Background { get; }

        /// <summary>The isolation zone's bounds (pixels); null for a run imported before they were read.</summary>
        public int? EjectionBound { get; }
        public int? SedimentationBound { get; }

        /// <summary>The run's cells that have a Trans image.</summary>
        public IReadOnlyList<Cell> Cells { get; }

        /// <summary>All cells of the run, with an image or without.</summary>
        public int RunCells { get; }

        /// <summary>The Trans image of <see cref="Cells"/>[<paramref name="index"/>] in gray, decoded on first use. An image that cannot be decoded throws, each time.</summary>
        public (byte[] Px, int W, int H) Gray(int index) => _gray[index] ??= ToGray(Cells[index].Png);

        /// <summary><see cref="Gray"/>, or false for an image that cannot be decoded (cut short, damaged).</summary>
        public bool TryGray(int index, out (byte[] Px, int W, int H) image)
        {
            try
            {
                image = Gray(index);
                return true;
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                image = default;
                return false;
            }
        }

        /// <summary>
        /// Reads the inputs of run <paramref name="cellenOneRunId"/> from the project, decoding its background; null when the
        /// run has no background image (nothing can be analysed without it).
        /// </summary>
        public static async Task<CellImageRunInputs?> LoadAsync(string projectDbPath, int cellenOneRunId, CancellationToken ct = default)
            => await new Reader(projectDbPath).ReadAsync(cellenOneRunId, ct);

        /// <summary>Decodes a PNG (or any image WPF reads) to 8-bit gray.</summary>
        public static (byte[] Px, int W, int H) ToGray(byte[] png)
        {
            if (DecodeCounter.Value is { } counter)
                Interlocked.Increment(ref counter.Count);
            var bi = new BitmapImage();
            bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = new MemoryStream(png); bi.EndInit(); bi.Freeze();
            var g = new FormatConvertedBitmap(bi, PixelFormats.Gray8, null, 0);
            int w = g.PixelWidth, h = g.PixelHeight;
            var px = new byte[w * h];
            g.CopyPixels(px, w, 0);
            return (px, w, h);
        }

        // Tests only: counts the images decoded in the calling flow while a count is open (CountDecodes).
        private static readonly AsyncLocal<DecodeCount?> DecodeCounter = new();

        /// <summary>The images decoded in one flow of work; see <see cref="CountDecodes"/>.</summary>
        public sealed class DecodeCount : IDisposable
        {
            internal int Count;
            public int Decoded => Volatile.Read(ref Count);
            public void Dispose() => DecodeCounter.Value = null;
        }

        /// <summary>Tests only: counts the images decoded by the calling flow (and the work it awaits) until disposed.</summary>
        public static DecodeCount CountDecodes() => DecodeCounter.Value = new DecodeCount();

        private sealed class Reader : DatabaseServiceBase
        {
            public Reader(string projectDbPath) : base(projectDbPath) { }

            public async Task<CellImageRunInputs?> ReadAsync(int runId, CancellationToken ct)
            {
                byte[]? backgroundPng = null;
                int? ejectionBound = null, sedimentationBound = null;
                await WithConnectionAsync(async conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT background_image, ejection_bound, sedimentation_bound FROM cellenone_runs WHERE cellenone_run_id=@r";
                    cmd.Parameters.AddWithValue("@r", runId);
                    using var rd = await cmd.ExecuteReaderAsync(ct);
                    if (await rd.ReadAsync(ct))
                    {
                        backgroundPng = rd.IsDBNull(0) ? null : (byte[])rd[0];
                        ejectionBound = rd.IsDBNull(1) ? (int?)null : rd.GetInt32(1);
                        sedimentationBound = rd.IsDBNull(2) ? (int?)null : rd.GetInt32(2);
                    }
                });
                if (backgroundPng == null)
                    return null;
                var background = ToGray(backgroundPng);

                var cells = new List<Cell>();
                int runCells = await ExecuteScalarAsync<int>("SELECT COUNT(*) FROM isolated_cells WHERE cellenone_run_id = @r",
                    cmd => cmd.Parameters.AddWithValue("@r", runId));
                await WithConnectionAsync(async conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"SELECT ic.cell_id, ic.image_x, ic.image_y, ic.diameter, ci.image_blob, ic.drop_no
                                        FROM isolated_cells ic
                                        JOIN cell_images ci ON ci.cell_id = ic.cell_id AND ci.channel = 'Trans'
                                        WHERE ic.cellenone_run_id = @r AND ci.image_blob IS NOT NULL";
                    cmd.Parameters.AddWithValue("@r", runId);
                    using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                        cells.Add(new Cell(reader.GetInt32(0), reader.GetInt32(5),
                                           reader.IsDBNull(1) ? null : reader.GetDouble(1),
                                           reader.IsDBNull(2) ? null : reader.GetDouble(2),
                                           reader.IsDBNull(3) ? null : reader.GetDouble(3),
                                           (byte[])reader[4]));
                });
                return new CellImageRunInputs(background, ejectionBound, sedimentationBound, cells, runCells);
            }
        }
    }
}

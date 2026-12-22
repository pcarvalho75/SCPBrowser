using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The doublet detector and the phenotype profiler read a run's images through one loader: given the same inputs they
/// decode every image once between them, and what they store is the same as when each reads the run on its own.
/// </summary>
public sealed class CellImageInputsTests : IDisposable
{
    private const int Size = 100, Cells = 6;
    private readonly string _folder = TestData.NewScratchFolder("cellimageinputs");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A gray frame of 200 with a dark disk (radius 12) at each centre.</summary>
    private static byte[] Png(params (int X, int Y)[] disks)
    {
        var px = new byte[Size * Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                px[y * Size + x] = disks.Any(d => (x - d.X) * (x - d.X) + (y - d.Y) * (y - d.Y) <= 144) ? (byte)40 : (byte)200;
        var image = BitmapSource.Create(Size, Size, 96, 96, PixelFormats.Gray8, null, px, Size);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>A project with one cellenONE run of <see cref="Cells"/> cells; the last cell's image holds two cells.</summary>
    private async Task<string> ProjectAsync(string name)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, name)).FullName, "project.db");
        var database = new ProjectDatabaseService(path);
        await database.CreateProjectAsync("images", "");
        int plate = await new PlateService(path).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await database.EnsureCellenOneTablesExistAsync();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var run = connection.CreateCommand();
            run.CommandText = "INSERT INTO cellenone_runs (cellenone_run_id, plate_id, background_image) VALUES (1, @plate, @bg)";
            run.Parameters.AddWithValue("@plate", plate);
            run.Parameters.AddWithValue("@bg", Png());
            run.ExecuteNonQuery();
            for (int c = 1; c <= Cells; c++)
            {
                using var cell = connection.CreateCommand();
                cell.CommandText = @"INSERT INTO isolated_cells (cell_id, cellenone_run_id, plate_id, drop_no, target_well, image_x, image_y, diameter)
                                         VALUES (@id, 1, @plate, @id, 'A' || @id, 50, 50, 24);
                                     INSERT INTO cell_images (cell_id, channel, image_blob) VALUES (@id, 'Trans', @png);";
                cell.Parameters.AddWithValue("@id", c);
                cell.Parameters.AddWithValue("@plate", plate);
                cell.Parameters.AddWithValue("@png", c == Cells ? Png((30, 50), (70, 50)) : Png((50, 50)));
                cell.ExecuteNonQuery();
            }
        }
        SqlitePools.Release(path);
        return path;
    }

    /// <summary>What the two analyses stored: each cell's blob count, and its features.</summary>
    private static (string BlobCounts, string Features) Stored(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        string Read(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var lines = new List<string>();
            while (reader.Read())
                lines.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            return string.Join("\n", lines);
        }
        var columns = new List<string>();
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(cell_features)";
            using var reader = info.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }
        return (Read("SELECT cell_id, blob_count FROM isolated_cells ORDER BY cell_id"),
                Read($"SELECT {string.Join(", ", columns)} FROM cell_features ORDER BY {string.Join(", ", columns)}"));
    }

    /// <summary>
    /// A second pass in which one image is damaged keeps that cell's features, says how many failed and why, and still
    /// measures the others again; one in which every image is damaged keeps them all.
    /// </summary>
    [Fact]
    public async Task ADamagedImageKeepsTheFeaturesItsCellHad()
    {
        string path = await ProjectAsync("damaged");
        await new CellPhenotypeService(path).AnalyzeRunAsync(1);
        string before = Stored(path).Features;
        Execute("UPDATE cell_images SET image_blob = x'0102' WHERE cell_id = 1; UPDATE cell_features SET value = -1 WHERE cell_id = 2");

        var check = await new CellPhenotypeService(path).AnalyzeRunAsync(1);
        Assert.Equal((Cells - 1, 1), (check!.Profiled, check.Failed));
        Assert.StartsWith("drop 1: ", check.FirstFailure);
        Assert.Equal(before, Stored(path).Features);

        Execute("UPDATE cell_images SET image_blob = x'0102'");
        var report = await CellImageAnalysis.AnalyzeRunAsync(path, 1);
        SqlitePools.Release(path);
        Assert.Null(report.Profiled);
        Assert.Contains(report.Problems, problem => problem.StartsWith($"{Cells} cell image(s) could not be measured (drop 1: ", StringComparison.Ordinal));
        Assert.Equal(before, Stored(path).Features);

        void Execute(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    [Fact]
    public async Task BothAnalysesDecodeEachImageOnceAndStoreWhatTheyStoreAlone()
    {
        string alone = await ProjectAsync("alone");
        string shared = await ProjectAsync("shared");

        int? flaggedAlone = (await new CellImageAnalysisService(alone).AnalyzeRunAsync(1))?.Flagged;
        int? profiledAlone = (await new CellPhenotypeService(alone).AnalyzeRunAsync(1))?.Profiled;

        int decoded;
        int? flagged, profiled;
        using (var count = CellImageRunInputs.CountDecodes())
        {
            var inputs = await CellImageRunInputs.LoadAsync(shared, 1);
            flagged = (await new CellImageAnalysisService(shared).AnalyzeRunAsync(1, null, default, inputs))?.Flagged;
            profiled = (await new CellPhenotypeService(shared).AnalyzeRunAsync(1, null, default, inputs))?.Profiled;
            decoded = count.Decoded;
        }
        SqlitePools.Release(alone, shared);

        Assert.Equal(Cells + 1, decoded);   // every cell's image and the background, once each
        Assert.Equal(1, flaggedAlone);
        Assert.Equal(Cells, profiledAlone);
        Assert.Equal((flaggedAlone, profiledAlone), (flagged, profiled));
        Assert.Equal(Stored(alone), Stored(shared));
    }
}

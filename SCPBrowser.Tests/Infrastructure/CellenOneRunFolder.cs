using System.Globalization;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Small synthetic cellenONE run folders: an isolation sheet with one Transmission row per drop, and the images it names
/// (gray frames with dark disks for cells). Nothing in them comes from a real run.
/// </summary>
internal static class CellenOneRunFolder
{
    public const int Width = 200, Height = 150;

    /// <summary>A gray frame of 200 with a dark disk (radius 12) at each centre.</summary>
    public static byte[] Image(params (int X, int Y)[] disks)
    {
        var px = new byte[Width * Height];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                px[y * Width + x] = disks.Any(d => (x - d.X) * (x - d.X) + (y - d.Y) * (y - d.Y) <= 144) ? (byte)40 : (byte)200;
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Gray8, null, px, Width)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    public static byte[] OneCell => Image((100, 75));
    public static byte[] TwoCells => Image((60, 75), (140, 75));

    /// <summary>The first bytes of an image: a PNG by its signature, and not one that can be decoded.</summary>
    public static byte[] CutShort => OneCell.Take(60).ToArray();

    public static string ImageName(int drop) => $"{drop}_Printed_T1_F1_Trans.png";

    /// <summary>
    /// Writes the run folder <paramref name="runDir"/>: one drop per entry of <paramref name="images"/> (drop 1 first; null
    /// for an image the sheet names and the folder lacks), and the background (null for none, not named either).
    /// <paramref name="number"/> writes a decimal number of the sheet; with a point when null.
    /// </summary>
    public static void Write(string runDir, IReadOnlyList<byte[]?> images, byte[]? background, Func<double, string>? number = null)
    {
        number ??= value => value.ToString(CultureInfo.InvariantCulture);
        Directory.CreateDirectory(runDir);
        if (background != null)
            File.WriteAllBytes(Path.Combine(runDir, "background.png"), background);
        var sheet = new List<string> { "header" };
        for (int i = 0; i < images.Count; i++)
        {
            int drop = i + 1;
            if (images[i] is { } image)
                File.WriteAllBytes(Path.Combine(runDir, ImageName(drop)), image);
            // Drop, channel, the well and position columns, then the measurements (X, Y in the image, diameter, elongation,
            // circularity, intensity), as the parser reads them.
            sheet.Add(string.Join('\t', drop.ToString(), "Transmission", "", "", "", "", "", "", "A" + drop, "1", "1", "10", "20",
                "", "", ImageName(drop), background != null ? "background.png" : ""));
        }
        File.WriteAllText(Path.Combine(runDir, "R_isolated.xls"), string.Join("\r\n", sheet), Encoding.Latin1);
    }

    /// <summary>A new project with one plate, in <paramref name="folder"/>.</summary>
    public static async Task<(string Project, int Plate)> ProjectAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db");
        var database = new ProjectDatabaseService(project);
        await database.CreateProjectAsync("cellenONE", "");
        await database.EnsureCellenOneTablesExistAsync();
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        return (project, plate);
    }

    /// <summary>The image count of each drop (blob_count), null where the image was not checked.</summary>
    public static Dictionary<int, int?> Counts(string project)
    {
        using var connection = new SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT drop_no, blob_count FROM isolated_cells ORDER BY drop_no";
        using var reader = command.ExecuteReader();
        var counts = new Dictionary<int, int?>();
        while (reader.Read())
            counts[reader.GetInt32(0)] = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        return counts;
    }

    public static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

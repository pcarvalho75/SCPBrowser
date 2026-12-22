using System.Text;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A cellenONE run brings only its own images into the project: a file its isolation sheet names outside the run folder
/// (a ".." or an absolute path) is never read, nor a file that is no PNG image or is too large, and each one is named in
/// a plain warning.
/// </summary>
public sealed class CellenOneImagePathTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("cellenonepaths");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A 1 by 1 PNG image.</summary>
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    /// <summary>One metadata row of the isolation sheet: drop, channel, the well and position columns, the image, the background.</summary>
    private static string SheetRow(int drop, string image, string background = "") =>
        string.Join('\t', new[] { drop.ToString(), "Transmission", "", "", "", "", "", "", "A" + drop, "1", "1", "10", "20", "", "", image, background });

    [Fact]
    public async Task FilesNamedOutsideTheRunFolderOrNotPngImagesAreNotReadAndEachIsNamed()
    {
        string runDir = Path.Combine(_folder, "plate.Run");
        string elsewhere = Path.Combine(_folder, "elsewhere");
        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(elsewhere);
        File.WriteAllBytes(Path.Combine(_folder, "outside.png"), Png);           // ..\outside.png from the run folder
        File.WriteAllBytes(Path.Combine(_folder, "background.png"), Png);        // ..\background.png
        string absolute = Path.Combine(elsewhere, "absolute.png");
        File.WriteAllBytes(absolute, Png);
        File.WriteAllBytes(Path.Combine(runDir, "inside.png"), Png);
        File.WriteAllText(Path.Combine(runDir, "fake.png"), "not an image");
        using (var huge = new FileStream(Path.Combine(runDir, "huge.png"), FileMode.Create))
        {
            huge.Write(Png, 0, 8);                                                 // a PNG's first bytes, then too many
            huge.SetLength(64L * 1024 * 1024 + 1);
        }
        File.WriteAllText(Path.Combine(runDir, "R_isolated.xls"), string.Join("\r\n",
            "header",
            SheetRow(1, @"..\outside.png", @"..\background.png"),
            SheetRow(2, absolute),
            SheetRow(3, "inside.png"),
            SheetRow(4, "fake.png"),
            SheetRow(5, "huge.png")), Encoding.Latin1);

        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("cellenONE", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });

        var importer = new CellenOneImportService(project);
        await importer.ImportRunAsync(runDir, plate);

        var imagesByDrop = new List<long>();
        bool background;
        using (var connection = new SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT c.drop_no FROM cell_images i JOIN isolated_cells c ON c.cell_id = i.cell_id ORDER BY c.drop_no";
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    imagesByDrop.Add(reader.GetInt64(0));
            command.CommandText = "SELECT COUNT(*) FROM cellenone_runs WHERE background_image IS NOT NULL";
            background = Convert.ToInt64(command.ExecuteScalar()) > 0;
        }
        SqlitePools.Release(project);

        // Only the PNG image inside the run folder is in the project.
        Assert.Equal([3L], imagesByDrop);
        Assert.False(background);
        // One warning per file not read, each naming it, and one for the check that was not made without a background.
        var warnings = (IReadOnlyList<string>?)typeof(CellenOneImportService).GetProperty("Warnings")?.GetValue(importer) ?? [];
        Assert.Equal(6, warnings.Count);
        Assert.Contains("no background image", warnings[^1]);
        foreach (string file in new[] { @"..\outside.png", @"..\background.png", absolute, "fake.png", "huge.png" })
            Assert.Single(warnings, w => w.Contains($"'{file}'"));
    }
}

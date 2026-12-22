using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A FASTA import (File > Import FASTA) makes the file the project's: its annotations and its path change together or
/// not at all, and a file with no protein entry is refused before anything changes.
/// </summary>
public sealed class FastaImportTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("fastaimport");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<string> ProjectAsync()
    {
        string path = Path.Combine(_folder, "project.db");
        var database = new ProjectDatabaseService(path);
        await database.CreateProjectAsync("FASTA", "");
        await database.EnsureProteinAnnotationsTableExistsAsync();
        await database.MigrateProteinAnnotationsAddSourceColumnAsync();
        SqlitePools.Release(path);
        return path;
    }

    private string Fasta(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    private const string TwoProteins =
        ">sp|P12345|ALBU_HUMAN Albumin OS=Homo sapiens OX=9606 GN=ALB PE=1 SV=2\nMKWVTFISLLFLFSSAYS\n" +
        ">sp|P68871|HBB_HUMAN Hemoglobin subunit beta OS=Homo sapiens OX=9606 GN=HBB PE=1 SV=2\nMVHLTPEEKSAVTALWGKV\n";

    /// <summary>The stored accessions, sorted, and the recorded FASTA path, read from the file.</summary>
    private static (string[] Accessions, string? Path) Stored(string project)
    {
        using var connection = new SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var accessions = connection.CreateCommand();
        accessions.CommandText = "SELECT accession FROM protein_annotations ORDER BY accession";
        var list = new List<string>();
        using (var reader = accessions.ExecuteReader())
            while (reader.Read())
                list.Add(reader.GetString(0));
        using var path = connection.CreateCommand();
        path.CommandText = "SELECT setting_value FROM project_settings WHERE setting_key = 'fasta_path'";
        return (list.ToArray(), path.ExecuteScalar() as string);
    }

    /// <summary>A header without a description names its accession, whichever of the forms it has.</summary>
    [Theory]
    [InlineData(">sp|P60709|ACTB_HUMAN", "P60709", "ACTB_HUMAN")]
    [InlineData(">tr|A0A123|A0A123_HUMAN", "A0A123", "A0A123_HUMAN")]
    [InlineData(">P60709|ACTB_HUMAN", "P60709", "ACTB_HUMAN")]
    [InlineData(">sp|P60709|ACTB_HUMAN Actin, cytoplasmic 1 OS=Homo sapiens OX=9606 GN=ACTB", "P60709", "ACTB_HUMAN")]
    [InlineData(">gi|12345", "gi|12345", null)]
    public void AHeaderWithoutADescriptionStillNamesItsAccession(string header, string accession, string? entryName)
    {
        var annotation = new FastaParserService(Path.Combine(_folder, "none.db")).ParseHeader(header);

        Assert.Equal(accession, annotation.Accession);
        Assert.Equal(entryName ?? "", annotation.EntryName ?? "");
    }

    /// <summary>Several headers of one accession are one protein: the count is of what the project holds, and the accession is named.</summary>
    [Fact]
    public async Task ARepeatedAccessionIsCountedOnceAndNamed()
    {
        string project = await ProjectAsync();
        string file = Fasta("repeated.fasta", TwoProteins +
            ">sp|P12345|ALBU_HUMAN Albumin, another OS=Homo sapiens OX=9606 GN=ALB2 PE=1 SV=3\nMKWV\n" +
            ">sp|P12345|ALBU_HUMAN Albumin, the last OS=Homo sapiens OX=9606 GN=ALB3 PE=1 SV=4\nMKWV\n");

        var imported = await new FastaParserService(project).ImportFastaAsync(file);
        var annotations = await new FastaParserService(project).GetAllAnnotationsAsync();
        SqlitePools.Release(project);

        Assert.Equal(2, imported.Proteins);
        Assert.Equal(Stored(project).Accessions.Length, imported.Proteins);
        Assert.Equal(["P12345"], imported.Repeated);
        Assert.Equal("1 accession has more than one entry in the file, and the last one gives the protein's name and gene: P12345.", imported.RepeatedText);
        Assert.Equal("ALB3", annotations["P12345"].GeneName);
    }

    [Fact]
    public async Task AFileWithNoProteinEntryIsRefusedAndChangesNothing()
    {
        string project = await ProjectAsync();
        string good = Fasta("good.fasta", TwoProteins);
        string wrong = Fasta("notes.txt", "these are notes, not a FASTA file\nline two\n");
        Assert.Equal(2, (await new FastaParserService(project).ImportFastaAsync(good)).Proteins);

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => new FastaParserService(project).ImportFastaAsync(wrong));
        SqlitePools.Release(project);

        Assert.Contains("notes.txt", refused.Message);
        Assert.Contains("unchanged", refused.Message);
        var stored = Stored(project);
        Assert.Equal(["P12345", "P68871"], stored.Accessions);
        Assert.Equal(good, stored.Path);
    }

    [Fact]
    public async Task AnImportRecordsItsPathWithItsAnnotationsAndAFailureChangesNeither()
    {
        string project = await ProjectAsync();
        string first = Fasta("first.fasta", TwoProteins);
        string second = Fasta("second.fasta", ">sp|Q99999|TEST_HUMAN Test protein OS=Homo sapiens GN=TST\nMAAA\n");
        Assert.Equal(2, (await new FastaParserService(project).ImportFastaAsync(first)).Proteins);
        SqlitePools.Release(project);
        var afterFirst = Stored(project);

        // The second import fails after its annotations are written and before its path is: both stay as they were.
        var failing = new FastaParserService(project);
        typeof(FastaParserService).GetField("_beforeFastaPathRecordedForTest", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(failing, new Action(() => throw new IOException("the disk went away")));
        await Assert.ThrowsAnyAsync<Exception>(() => failing.ImportFastaAsync(second));
        SqlitePools.Release(project);

        Assert.Equal(first, afterFirst.Path);
        Assert.Equal(["P12345", "P68871"], afterFirst.Accessions);
        var afterFailure = Stored(project);
        Assert.Equal(afterFirst.Accessions, afterFailure.Accessions);
        Assert.Equal(first, afterFailure.Path);
    }
}

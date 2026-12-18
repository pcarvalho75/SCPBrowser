using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>Small in-memory data sets and throw-away project files for classification tests.</summary>
public static class TestProjects
{
    /// <summary>
    /// A new project file in a scratch folder with the app's full schema and <paramref name="reference"/> written as
    /// its reference, the way an import of a reference stores it.
    /// </summary>
    public static async Task<string> CreateWithReferenceAsync(TranscriptomicDatabase reference)
    {
        string path = Path.Combine(TestData.NewScratchFolder("project"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        var parsed = new ParsedTranscriptomicData
        {
            CellTypeProfiles = reference.CellTypeProfiles.Values.ToList(),
            CellTypeMetadata = reference.CellTypeMetadata.Values.ToList(),
            ExpressionScale = reference.ExpressionScale,
            DetectionScale = reference.DetectionScale,
        };
        await new ReferenceDataService().WriteTranscriptomicDataAsync(path, parsed);
        SqlitePools.Release(path);
        return path;
    }

    /// <summary>
    /// Registers <paramref name="runs"/> in the project as the runs of one plate and one import (import 1), so that
    /// classifications of those runs can be stored, and sets the project's classification method.
    /// </summary>
    public static async Task AddRunsAsync(string path, IEnumerable<string> runs, string classificationMethod)
    {
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var tx = connection.BeginTransaction();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = @"
                    INSERT INTO plates (project_id, plate_name) VALUES ((SELECT project_id FROM project_info LIMIT 1), 'Plate 1');
                    INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                        VALUES (last_insert_rowid(), 'test.parquet', 'test', '2026-12-05', 0, 0, 0, '{}');";
                await command.ExecuteNonQueryAsync();
            }
            using (var command = connection.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = @"INSERT INTO raw_files (import_id, plate_id, raw_file_name)
                    VALUES ((SELECT MAX(import_id) FROM parquet_imports), (SELECT MAX(plate_id) FROM plates), @run)";
                var name = command.Parameters.Add("@run", SqliteType.Text);
                foreach (var run in runs)
                {
                    name.Value = run;
                    await command.ExecuteNonQueryAsync();
                }
            }
            await tx.CommitAsync();
        }
        await new ProjectDatabaseService(path).SetSettingAsync("classification_method", classificationMethod);
        SqlitePools.Release(path);
    }

    /// <summary>Gene name of gene number <paramref name="i"/> in the synthetic data sets.</summary>
    public static string Gene(int i) => $"GENE{i:D4}";

    /// <summary>
    /// Synthetic gene-keyed data: <paramref name="runs"/> runs, each detecting genes 0 to <paramref name="genes"/>-1
    /// with abundance falling with the gene number (run r of class "A" when r is even, "B" otherwise, recorded as
    /// the biological condition). One protein group per gene, named P0000, P0001, ...
    /// </summary>
    public static ProteomicsData GeneData(int runs, int genes)
    {
        var data = new ProteomicsData();
        for (int r = 0; r < runs; r++)
        {
            string run = $"run{r:D2}";
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = r % 2 == 0 ? "A" : "B";
        }
        for (int g = 0; g < genes; g++)
        {
            string protein = $"P{g:D4}";
            data.ProteinToGeneMap[protein] = Gene(g);
            var perRun = new Dictionary<string, double>();
            for (int r = 0; r < runs; r++)
                perRun[$"run{r:D2}"] = 1000.0 * (genes - g) + (r % 2 == 0 ? g % 7 : (genes - g) % 5) * 100.0 + r;
            data.ProteinQuantMatrix[protein] = perRun;
        }
        data.TotalRawFiles = runs;
        return data;
    }

    /// <summary>
    /// Synthetic gene-keyed data of <paramref name="classes"/> classes (C0, C1, ...) with
    /// <paramref name="cellsPerClass"/> cells each: a shared abundance backbone, each class four times higher on its own
    /// genes (gene g belongs to class g mod classes), multiplicative noise and about 10% of values not detected, all
    /// drawn from <paramref name="seed"/>. One protein group per gene; the class is the biological condition.
    /// </summary>
    public static ProteomicsData ClassData(int classes, int cellsPerClass, int genes, int seed)
    {
        var rng = new Random(seed);
        var data = new ProteomicsData();
        for (int c = 0; c < classes; c++)
            for (int i = 0; i < cellsPerClass; i++)
            {
                string run = $"C{c}_cell{i:D2}";
                data.RawFileNames.Add(run);
                data.BiologicalConditionPerFile[run] = $"C{c}";
            }
        for (int g = 0; g < genes; g++)
        {
            string protein = $"P{g:D4}";
            data.ProteinToGeneMap[protein] = Gene(g);
            var perRun = new Dictionary<string, double>();
            foreach (string run in data.RawFileNames)
            {
                if (rng.NextDouble() < 0.10) continue;
                int c = run[1] - '0';
                double level = 1000.0 * (genes - g) * (g % classes == c ? 4.0 : 1.0);
                perRun[run] = level * (0.6 + 0.8 * rng.NextDouble());
            }
            data.ProteinQuantMatrix[protein] = perRun;
        }
        data.TotalRawFiles = data.RawFileNames.Count;
        return data;
    }

    /// <summary>
    /// Three classes of 4 cells in which each cell keeps only the genes of its own class, and a reference whose class
    /// profiles hold only their own genes: every cell can be scored against one class only, so a Profile call of it has
    /// no runner-up.
    /// </summary>
    public static (ProteomicsData Data, TranscriptomicDatabase Reference) OwnGenesOnly(int genes = 300)
    {
        var data = ClassData(classes: 3, cellsPerClass: 4, genes: genes, seed: 7);
        for (int g = 0; g < genes; g++)
            foreach (string run in data.RawFileNames)
                if (data.BiologicalConditionPerFile[run] != $"C{g % 3}")
                    data.ProteinQuantMatrix[$"P{g:D4}"].Remove(run);
        var reference = Reference(Enumerable.Range(0, genes).Select(Gene).ToList(), ["C0", "C1", "C2"]);
        foreach (var (name, profile) in reference.CellTypeProfiles)
            foreach (int g in Enumerable.Range(0, genes).Where(g => $"C{g % 3}" != name))
            {
                profile.MedianExpression.Remove(Gene(g));
                profile.MeanExpression.Remove(Gene(g));
                profile.PercentExpressing.Remove(Gene(g));
            }
        return (data, reference);
    }

    /// <summary>
    /// A two-class reference (A and B) over the given feature names, every feature detected in every cell of a class.
    /// </summary>
    public static TranscriptomicDatabase Reference(IReadOnlyList<string> features) => Reference(features, ["A", "B"]);

    /// <summary>A reference over the given features with one profile per class name.</summary>
    public static TranscriptomicDatabase Reference(IReadOnlyList<string> features, IReadOnlyList<string> classes)
    {
        var db = new TranscriptomicDatabase();
        foreach (string cls in classes)
        {
            var profile = new CellTypeProfile { CellType = cls, CellCount = 5 };
            for (int i = 0; i < features.Count; i++)
            {
                double level = cls == "A" ? 20.0 - i * 0.01 : 10.0 + (i * 37 % features.Count) * 0.01;
                profile.MedianExpression[features[i]] = level;
                profile.MeanExpression[features[i]] = level;
                profile.PercentExpressing[features[i]] = 100.0;
            }
            db.CellTypeProfiles[cls] = profile;
            db.CellTypeMetadata[cls] = new CellTypeMetadata { CellType = cls, CellCount = 5, GenesExpressed = features.Count };
        }
        return db;
    }
}

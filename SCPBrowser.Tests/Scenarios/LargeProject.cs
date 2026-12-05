using Microsoft.Data.Sqlite;
using Parquet;
using Parquet.Schema;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Views;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>
/// A large synthetic project for timings, laid out as the app expects (project.db beside an imports folder holding one
/// DIA-NN style report): <c>runs</c> cells on eight plates and five conditions, each protein detected in a cell with a
/// probability that falls with its index, one precursor per protein and cell. Written in row groups, so a report of
/// millions of rows never sits in memory at once. The same seed gives the same project.
/// </summary>
internal static class LargeProject
{
    public const int Plates = 8;
    public static readonly string[] Conditions = ["A", "B", "C", "D", "E"];

    /// <summary>Creates the project in <paramref name="folder"/> and returns the path of its project.db and its row count.</summary>
    public static async Task<(string Project, long Rows)> CreateAsync(string folder, int runs = 3000, int proteins = 5000, int seed = 3000)
    {
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("large synthetic project", "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");

        var plateService = new PlateService(project);
        var plateIds = new int[Plates];
        for (int p = 0; p < Plates; p++)
            plateIds[p] = await plateService.CreatePlateAsync(new PlateInfo { PlateName = $"Plate {p + 1}" });

        string[] runNames = Enumerable.Range(0, runs).Select(r => $"cell{r:D5}").ToArray();
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        long rows = await WriteReportAsync(Path.Combine(imports, "report.parquet"), runNames, proteins, seed);

        var plateOf = runNames.Select((run, r) => (run, plate: plateIds[r * Plates / runs])).ToDictionary(x => x.run, x => x.plate);
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plateIds[0], plateOf);
        using (var connection = new SqliteConnection($"Data Source={project}"))
        {
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE raw_files SET biological_condition = $condition WHERE raw_file_name = $run";
            var condition = command.Parameters.Add("$condition", SqliteType.Text);
            var run = command.Parameters.Add("$run", SqliteType.Text);
            for (int r = 0; r < runs; r++)
            {
                condition.Value = Conditions[r % Conditions.Length];
                run.Value = runNames[r];
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        SqlitePools.Release(project);
        return (project, rows);
    }

    // One row group per 100 cells. Protein p is detected with probability 0.9 - 0.7 p / proteins, at a level that
    // falls with p, shifted by the cell's condition on one protein in five.
    private static async Task<long> WriteReportAsync(string path, string[] runs, int proteins, int seed)
    {
        var fields = new List<DataField>
        {
            new DataField<string>("Run"),
            new DataField<string>("Protein.Group"),
            new DataField<string>("Protein.Ids"),
            new DataField<string>("Genes"),
            new DataField<string>(ColumnMapping.DefaultPeptideColumn),
            new DataField<string>("Modified.Sequence"),
            new DataField<double>(ColumnMapping.DefaultQuantityColumn),
            new DataField<float>("Q.Value"),
            new DataField<float>("PG.Q.Value"),
        };
        var schema = new ParquetSchema(fields.Cast<Field>().ToArray());
        string[] proteinIds = Enumerable.Range(0, proteins).Select(p => $"P{p:D5}").ToArray();
        string[] genes = Enumerable.Range(0, proteins).Select(p => $"GENE{p:D5}").ToArray();
        string[] peptides = Enumerable.Range(0, proteins).Select(p => $"PEPTIDE{p:D5}K").ToArray();
        var rng = new Random(seed);
        long total = 0;

        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, stream);
        for (int start = 0; start < runs.Length; start += 100)
        {
            var run = new List<string>();
            var protein = new List<string>();
            var gene = new List<string>();
            var peptide = new List<string>();
            var quantity = new List<double>();
            for (int r = start; r < Math.Min(runs.Length, start + 100); r++)
            {
                int condition = r % Conditions.Length;
                for (int p = 0; p < proteins; p++)
                {
                    if (rng.NextDouble() >= 0.9 - 0.7 * p / proteins)
                        continue;
                    double level = Math.Pow(2, 22 - 10.0 * p / proteins + rng.NextDouble() + (p % 5 == condition ? 1.5 : 0));
                    run.Add(runs[r]);
                    protein.Add(proteinIds[p]);
                    gene.Add(genes[p]);
                    peptide.Add(peptides[p]);
                    quantity.Add(level);
                }
            }
            using var group = writer.CreateRowGroup();
            await group.WriteAsync(fields[0], run.ToArray());
            await group.WriteAsync(fields[1], protein.ToArray());
            await group.WriteAsync(fields[2], protein.ToArray());
            await group.WriteAsync(fields[3], gene.ToArray());
            await group.WriteAsync(fields[4], peptide.ToArray());
            await group.WriteAsync(fields[5], peptide.ToArray());
            await group.WriteAsync(fields[6], new ReadOnlyMemory<double>(quantity.ToArray()));
            await group.WriteAsync(fields[7], new ReadOnlyMemory<float>(Enumerable.Repeat(0.001f, run.Count).ToArray()));
            await group.WriteAsync(fields[8], new ReadOnlyMemory<float>(Enumerable.Repeat(0.001f, run.Count).ToArray()));
            total += run.Count;
        }
        return total;
    }
}

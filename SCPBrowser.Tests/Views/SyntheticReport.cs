using Parquet;
using Parquet.Schema;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Views;

/// <summary>One precursor row of a synthetic DIA-NN report.</summary>
internal sealed record ReportRow(
    string Run,
    string ProteinGroup,
    string Peptide,
    double Quantity,
    float QValue = 0.001f,
    float ProteinQValue = 0.001f,
    string Genes = "");

/// <summary>
/// Writes small DIA-NN style parquet reports (the columns the reader maps, plus Q.Value and PG.Q.Value) and stores
/// projects whose runs come from them, so tests can drive the report reader and the views on known rows.
/// </summary>
internal static class SyntheticReport
{
    /// <summary>The column mapping the app uses for a DIA-NN report.</summary>
    public static ColumnMapping Mapping => new()
    {
        RawFileColumn = "Run",
        ProteinGroupColumn = "Protein.Group",
        PeptideColumn = ColumnMapping.DefaultPeptideColumn,
        TotalIonCurrentColumn = ColumnMapping.DefaultQuantityColumn,
    };

    /// <summary>
    /// Writes <paramref name="rows"/> to a parquet report at <paramref name="path"/>. The q-value columns are left out
    /// when <paramref name="withQValues"/> is false, as in a report without confidence columns.
    /// </summary>
    public static async Task WriteAsync(string path, IReadOnlyList<ReportRow> rows, bool withQValues = true)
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
        };
        if (withQValues)
        {
            fields.Add(new DataField<float>("Q.Value"));
            fields.Add(new DataField<float>("PG.Q.Value"));
        }
        var schema = new ParquetSchema(fields.Cast<Field>().ToArray());

        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, stream);
        using var group = writer.CreateRowGroup();
        await group.WriteAsync(fields[0], rows.Select(r => r.Run).ToArray());
        await group.WriteAsync(fields[1], rows.Select(r => r.ProteinGroup).ToArray());
        await group.WriteAsync(fields[2], rows.Select(r => r.ProteinGroup).ToArray());
        await group.WriteAsync(fields[3], rows.Select(r => r.Genes).ToArray());
        await group.WriteAsync(fields[4], rows.Select(r => r.Peptide).ToArray());
        await group.WriteAsync(fields[5], rows.Select(r => r.Peptide).ToArray());
        await group.WriteAsync(fields[6], new ReadOnlyMemory<double>(rows.Select(r => r.Quantity).ToArray()));
        if (withQValues)
        {
            await group.WriteAsync(fields[7], new ReadOnlyMemory<float>(rows.Select(r => r.QValue).ToArray()));
            await group.WriteAsync(fields[8], new ReadOnlyMemory<float>(rows.Select(r => r.ProteinQValue).ToArray()));
        }
    }

    /// <summary>
    /// Records one import of <paramref name="reportFileName"/> under the plate <paramref name="importPlateId"/> and its
    /// runs, each under the plate <paramref name="plateOfRun"/> gives it (the import dialog lets each run be re-pointed
    /// to another plate). <paramref name="fileHash"/> is the content hash recorded for the import (a random one when
    /// null). Returns the stored runs.
    /// </summary>
    public static async Task<List<RawFileInfo>> StoreImportAsync(
        string projectPath, string reportFileName, int importPlateId, IReadOnlyDictionary<string, int> plateOfRun,
        string? fileHash = null)
    {
        var service = new ParquetDataService(projectPath);
        int importId = await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = importPlateId,
            FileName = reportFileName,
            FileHash = fileHash ?? Guid.NewGuid().ToString("N"),
            ImportTimestamp = DateTime.Now,
        });
        var runs = plateOfRun.Select(kv => new RawFileInfo
        {
            RawFileName = kv.Key,
            PlateId = kv.Value,
            ProteinCount = 1,
            PeptideCount = 1,
            TotalIonCurrent = 1000,
        }).ToList();
        return await service.InsertRawFilesAsync(importId, runs);
    }
}
